using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;

namespace TournamentAssistant.Utilities
{
    class ScoreSendingQueue
    {
        private readonly ConcurrentQueue<(string[] audience, RealtimeScore score)> _scoreQueue = new ConcurrentQueue<(string[], RealtimeScore)>();

        private int _sendingScores; // 1 while a send loop is running
        private readonly PluginClient _client;

        public ScoreSendingQueue(PluginClient client)
        {
            _client = client;
        }

        public void Enqueue(string[] audience, RealtimeScore score)
        {
            _scoreQueue.Enqueue((audience, score));

            // start background sender if not already running
            if (Interlocked.CompareExchange(ref _sendingScores, 1, 0) == 0)
            {
                _ = Task.Run(ProcessQueue);
            }
        }

        private async Task ProcessQueue()
        {
            do
            {
                while (_scoreQueue.TryDequeue(out var item))
                {
                    // only send the latest score if multiple queued up
                    while (_scoreQueue.TryDequeue(out var newerItem))
                    {
                        item = newerItem;
                    }

                    try
                    {
                        await _client.SendRealtimeScore(item.audience, item.score);
                    }
                    catch (Exception e)
                    {
                        Logger.Error($"Failed to send score: {e}");
                    }
                }

                Interlocked.Exchange(ref _sendingScores, 0);

                // re-check in case a score arrived right before we exited
            } while (!_scoreQueue.IsEmpty && Interlocked.CompareExchange(ref _sendingScores, 1, 0) == 0);
        }
    }
}