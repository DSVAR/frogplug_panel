using System.Collections.Concurrent;

namespace FrogPlug.Server.Services;

/// <summary>
/// Отслеживает сбои и «флаппинг» Exit-нод, выводя нестабильные ноды в карантин с гистерезисом.
/// </summary>
public sealed class ExitHealthTracker
{
    private static readonly TimeSpan FlapWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan QuarantineDuration = TimeSpan.FromMinutes(15);
    private const int FailuresToQuarantine = 2;
    private const int FlapsInWindowToQuarantine = 3;
    private const int SuccessesToRecover = 5;

    private sealed class NodeState
    {
        public readonly object Gate = new();
        public readonly Queue<DateTime> RecentFailures = new();
        public int ConsecutiveFailures;
        public int ConsecutiveSuccesses;
        public DateTime? QuarantinedUntil;
    }

    private readonly ConcurrentDictionary<int, NodeState> states = new();

    public bool IsQuarantined(int nodeId)
    {
        if (!states.TryGetValue(nodeId, out var state))
        {
            return false;
        }

        lock (state.Gate)
        {
            return state.QuarantinedUntil is not null;
        }
    }

    /// <summary>
    /// Регистрирует сбой Exit-ноды. Возвращает true, если нода только что перешла в карантин.
    /// </summary>
    public bool RecordFailure(int nodeId, DateTime utcNow, bool canQuarantine)
    {
        var state = states.GetOrAdd(nodeId, _ => new NodeState());
        lock (state.Gate)
        {
            state.ConsecutiveFailures++;
            state.ConsecutiveSuccesses = 0;
            state.RecentFailures.Enqueue(utcNow);
            while (state.RecentFailures.Count > 0 && utcNow - state.RecentFailures.Peek() > FlapWindow)
            {
                state.RecentFailures.Dequeue();
            }

            if (!canQuarantine)
            {
                return false;
            }

            var shouldQuarantine = state.ConsecutiveFailures >= FailuresToQuarantine
                || state.RecentFailures.Count >= FlapsInWindowToQuarantine;
            if (!shouldQuarantine)
            {
                return false;
            }

            var wasQuarantined = state.QuarantinedUntil is not null;
            state.QuarantinedUntil = utcNow + QuarantineDuration;
            return !wasQuarantined;
        }
    }

    /// <summary>
    /// Регистрирует успешную проверку Exit-ноды. Возвращает true, если карантин снят после серии успехов.
    /// </summary>
    public bool RecordSuccess(int nodeId, DateTime utcNow)
    {
        if (!states.TryGetValue(nodeId, out var state))
        {
            return false;
        }

        lock (state.Gate)
        {
            state.ConsecutiveFailures = 0;
            if (state.QuarantinedUntil is not { } until)
            {
                return false;
            }

            if (utcNow < until)
            {
                return false;
            }

            state.ConsecutiveSuccesses++;
            if (state.ConsecutiveSuccesses < SuccessesToRecover)
            {
                return false;
            }

            state.QuarantinedUntil = null;
            state.ConsecutiveSuccesses = 0;
            state.RecentFailures.Clear();
            return true;
        }
    }
}
