namespace LiveCaptionsTranslator.models
{
    // Single-slot serialized translation queue with two-stage timeout protection:
    // 1) Queue-wait expiration (checked before inference starts, zero GPU cost)
    // 2) Pure inference timeout (enforced by TranslateAPI while occupying the single slot)
    // Complete sentences (EOS / force-split) take priority over partial previews and preempt
    // any in-flight partial translation.
    public class TranslationTaskQueue
    {
        private const int MAX_COMPLETE_QUEUE = 4;
        private const double MAX_PARTIAL_AGE_SECONDS = 5.0;

        private readonly object _lock = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly Queue<QueuedTranslation> completeQueue = new();
        private QueuedTranslation? pendingPartial;

        private CancellationTokenSource? currentCts;
        private bool currentIsComplete;

        private (string translatedText, bool isChoke) output;
        public (string translatedText, bool isChoke) Output
        {
            get { lock (_lock) return output; }
            private set { lock (_lock) output = value; }
        }

        public TranslationTaskQueue()
        {
            output = (string.Empty, false);
            _ = Task.Run(DrainLoop);
        }

        public void Enqueue(Func<CancellationToken, Task<(string, bool)>> worker, string originalText,
            bool isComplete = false)
        {
            var now = DateTime.UtcNow;
            var item = new QueuedTranslation(worker, originalText, isComplete, now);
            List<QueuedTranslation>? dropped = null;
            CancellationTokenSource? partialToCancel = null;
            bool shouldSignal = false;

            lock (_lock)
            {
                if (isComplete)
                {
                    int waitLimit = Translator.Setting?.MaxQueueWaitSeconds ?? 10;
                    // Evict already-expired items before adding the new one.
                    while (completeQueue.Count > 0 &&
                           (now - completeQueue.Peek().QueuedAt).TotalSeconds >= waitLimit)
                    {
                        dropped ??= new List<QueuedTranslation>();
                        dropped.Add(completeQueue.Dequeue());
                    }
                    // Keep the queue bounded so live subtitles never turn into a delayed replay.
                    while (completeQueue.Count >= MAX_COMPLETE_QUEUE)
                    {
                        dropped ??= new List<QueuedTranslation>();
                        dropped.Add(completeQueue.Dequeue());
                    }

                    completeQueue.Enqueue(item);
                    // Complete sentences always take precedence over partial previews.
                    pendingPartial = null;
                    if (currentCts != null && !currentIsComplete)
                        partialToCancel = currentCts;
                    shouldSignal = true;
                }
                else
                {
                    // Drop partial previews while complete sentences are queued or running.
                    if (completeQueue.Count > 0 || (currentCts != null && currentIsComplete))
                        return;

                    // Single replaceable slot: only keep the freshest partial text.
                    pendingPartial = item;
                    shouldSignal = true;
                }
            }

            if (partialToCancel != null)
            {
                try { partialToCancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            if (dropped != null)
            {
                int waitLimit = Translator.Setting?.MaxQueueWaitSeconds ?? 10;
                foreach (var stale in dropped)
                {
                    _ = LogSkippedAsync(stale, waitLimit);
                }
            }

            if (shouldSignal)
                _signal.Release();
        }

        private async Task DrainLoop()
        {
            while (true)
            {
                await _signal.WaitAsync().ConfigureAwait(false);

                while (true)
                {
                    QueuedTranslation? next = null;
                    List<QueuedTranslation>? expiredCompletes = null;
                    int waitLimit = Translator.Setting?.MaxQueueWaitSeconds ?? 10;
                    var now = DateTime.UtcNow;

                    lock (_lock)
                    {
                        while (completeQueue.Count > 0)
                        {
                            var candidate = completeQueue.Dequeue();
                            if ((now - candidate.QueuedAt).TotalSeconds >= waitLimit)
                            {
                                expiredCompletes ??= new List<QueuedTranslation>();
                                expiredCompletes.Add(candidate);
                                continue;
                            }
                            next = candidate;
                            break;
                        }

                        if (next == null && pendingPartial != null)
                        {
                            var candidate = pendingPartial;
                            pendingPartial = null;
                            if ((now - candidate.QueuedAt).TotalSeconds < MAX_PARTIAL_AGE_SECONDS)
                                next = candidate;
                        }

                        if (next != null)
                        {
                            currentCts = new CancellationTokenSource();
                            currentIsComplete = next.IsComplete;
                        }
                    }

                    if (expiredCompletes != null)
                    {
                        foreach (var stale in expiredCompletes)
                            await LogSkippedAsync(stale, waitLimit).ConfigureAwait(false);
                    }

                    if (next == null)
                        break;

                    var cts = currentCts!;
                    try
                    {
                        var result = await next.Worker(cts.Token).ConfigureAwait(false);
                        if (cts.IsCancellationRequested)
                            continue;

                        Output = result;
                        var translatedText = result.Item1;

                        bool isOverwrite = await Translator.IsOverwrite(next.OriginalText).ConfigureAwait(false);
                        if (!isOverwrite)
                            await Translator.AddContexts().ConfigureAwait(false);
                        await Translator.Log(next.OriginalText, translatedText, isOverwrite).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Preempted partial preview; immediately loop to process the waiting complete sentence.
                    }
                    catch (Exception ex)
                    {
                        Output = ($"[ERROR] Translation Failed: {ex.Message}", next.IsComplete);
                    }
                    finally
                    {
                        lock (_lock)
                        {
                            currentCts = null;
                            currentIsComplete = false;
                        }
                        cts.Dispose();
                    }
                }
            }
        }

        private static async Task LogSkippedAsync(QueuedTranslation stale, int waitLimit)
        {
            double waited = Math.Max(0, (DateTime.UtcNow - stale.QueuedAt).TotalSeconds);
            string msg = $"[SKIPPED] Dropped before inference (queued {waited:F1}s, limit {waitLimit}s)";
            await Translator.Log(stale.OriginalText, msg, isOverwrite: false).ConfigureAwait(false);
        }

        private sealed class QueuedTranslation(
            Func<CancellationToken, Task<(string, bool)>> worker,
            string originalText,
            bool isComplete,
            DateTime queuedAt)
        {
            public Func<CancellationToken, Task<(string, bool)>> Worker { get; } = worker;
            public string OriginalText { get; } = originalText;
            public bool IsComplete { get; } = isComplete;
            public DateTime QueuedAt { get; } = queuedAt;
        }
    }
}
