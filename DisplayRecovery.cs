namespace DualPlay;

internal sealed class DisplayRecovery
{
    private bool peerWasMissing;
    private (string? Primary, bool Tv, bool Monitor, bool Extended)? observed;
    private long observedAt;
    private bool handled;

    internal void Reset()
    {
        observed = null;
        peerWasMissing = false;
        handled = false;
    }

    internal Mode? Observe(Mode selected, string tvId, string monitorId, string? primary,
        bool tvAvailable, bool monitorAvailable, bool peerActive, bool allowWrite, long now)
    {
        var state = (primary, tvAvailable, monitorAvailable, peerActive);
        if (observed != state)
        {
            observed = state;
            observedAt = now;
            handled = false;
            return null;
        }
        if (now - observedAt < 1500) return null;

        if (!tvAvailable || !monitorAvailable)
        {
            peerWasMissing |= tvAvailable != monitorAvailable;
            if (handled || !allowWrite || tvAvailable == monitorAvailable) return null;
            var survivingId = tvAvailable ? tvId : monitorId;
            handled = true;
            if (primary == survivingId) return null; // Windows has already moved the desktop.
            return tvAvailable ? Mode.Tv : Mode.Monitor;
        }

        if (!peerWasMissing || !selected.IsShared() || handled || !allowWrite || primary is null) return null;
        peerWasMissing = false;
        handled = true;
        if (peerActive) return null; // Keep the topology and primary that Windows already restored.
        return primary == tvId ? Mode.TvWithMonitor : Mode.MonitorWithTv;
    }
}
