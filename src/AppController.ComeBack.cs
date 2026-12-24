using System;
using System.Windows.Threading;

namespace InfiniDesktop
{
    /// <summary>#76 (Phase 40): the watcher that starts InfiniDesktop again after a crash or freeze, and start with Windows.</summary>
    internal sealed partial class AppController
    {
        private DispatcherTimer _watcherCheck;
        private bool _startAtLoginApplied, _restartApplied;

        private void StartComeBack()
        {
            Watcher.ShowNote();
            _startAtLoginApplied = _settings.StartAtLogin;
            if (_settings.StartAtLogin) LoginStart.Apply(true); // kept pointing here if the folder moved
            _restartApplied = _settings.RestartAfterCrash;
            WatchNow();
            // A watcher that was ended (Task Manager) is replaced.
            _watcherCheck = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (s, e) => WatchNow(), _dispatcher);
            _watcherCheck.Start();
        }

        private void WatchNow() =>
            Watcher.EnsureRunning(_settings.RestartAfterCrash && !_options.Windowed, _settings.FrozenSeconds, _options.Args);

        private void ComeBackSettingsChanged()
        {
            if (_watcherCheck == null) return; // not started yet
            if (_settings.StartAtLogin != _startAtLoginApplied)
            {
                _startAtLoginApplied = _settings.StartAtLogin;
                LoginStart.Apply(_settings.StartAtLogin);
            }
            if (_settings.RestartAfterCrash != _restartApplied)
            {
                _restartApplied = _settings.RestartAfterCrash;
                if (_restartApplied) WatchNow(); else Watcher.StopRunning();
            }
        }
    }
}
