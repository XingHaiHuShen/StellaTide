using Microsoft.Win32;

namespace StellaTide.Infrastructure.Windows;

internal sealed class SystemClockMonitor : IDisposable
{
    private readonly Action _recheck;

    internal SystemClockMonitor(Action recheck)
    {
        _recheck = recheck;
        SystemEvents.TimeChanged += OnTimeChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnTimeChanged(object? sender, EventArgs e) => _recheck();

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _recheck();
        }
    }

    public void Dispose()
    {
        SystemEvents.TimeChanged -= OnTimeChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }
}
