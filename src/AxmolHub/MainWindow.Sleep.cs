using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

public partial class MainWindow
{
    private enum SleepState { Off, Armed, CountingDown }
    private const int CountdownSeconds = 30;
    private SleepState _sleepState;
    private PowerControl? _power;
    private readonly DispatcherTimer _sleepTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _sleepDeadline, _tasksAtCountdown;
    private bool _sleepSyncPosted, _tasksBusy;

    private void InitializeSleep()
    {
        _power = PowerControl.Create(ex => ShowFeedback(UserFeedback.Warning(
            string.Format(HubStrings.Get("KeepAwakeFailed"), ex.Message), "keep-awake")));
        _power.Acquired += QueueSleepSync;
        ToastStack.Children.Remove(SleepToast);
        SleepButton.Click += (_, _) => ToggleSleep();
        SleepCheck.Click += (_, _) => ToggleSleep();
        SleepCancel.Click += (_, _) => SetSleepState(SleepState.Off);
        SleepNow.Click += async (_, _) => await SleepNowAsync();
        _sleepTimer.Tick += async (_, _) =>
        {
            if (Environment.TickCount64 >= _sleepDeadline) await SleepNowAsync();
            else RenderCountdown();
        };
        SyncSleep();
    }

    private bool TasksBusy => TaskQueue.Instance.ActiveCount > 0 || _workspace.IsBusy;
    private bool CanArmSleep => TasksBusy || _chat.HasUnattendedWork;

    private void ToggleSleep()
    {
        if (_sleepState != SleepState.Off || !CanArmSleep) SetSleepState(SleepState.Off);
        else SetSleepState(SleepState.Armed);
    }

    private void CancelForDecision()
    {
        SetSleepState(SleepState.Off);
        ShowFeedback(UserFeedback.Warning(HubStrings.Get("SleepNeedsDecision"), "sleep-decision"));
    }

    private void SetSleepState(SleepState state)
    {
        if (_sleepState == SleepState.CountingDown)
        {
            _sleepTimer.Stop();
            ToastStack.Children.Remove(SleepToast);
        }
        _sleepState = state;
        if (state == SleepState.CountingDown)
        {
            _tasksAtCountdown = TaskQueue.Instance.StartCount;
            _sleepDeadline = Environment.TickCount64 + CountdownSeconds * 1000;
            SleepNow.IsEnabled = true;
            ToastStack.Children.Insert(0, SleepToast);
            _sleepTimer.Start();
        }
        SyncSleep();
    }

    // Chat notifications can precede a group handoff, goal continuation or wake queue drain.
    // Observe the settled state once per dispatcher turn, but never defer a countdown interruption.
    private void QueueSleepSync()
    {
        if (_power is null) return;
        if (_sleepState == SleepState.CountingDown) { SyncSleep(); return; }
        if (_sleepSyncPosted) return;
        _sleepSyncPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _sleepSyncPosted = false;
            SyncSleep();
        });
    }

    private void SyncSleep()
    {
        if (_power is null) return;
        _tasksBusy = TasksBusy;
        if (_sleepState != SleepState.Off && _chat.HasPendingRunDecision)
        {
            CancelForDecision();
            return;
        }
        var busy = _tasksBusy || _chat.HasWorkToFinish;
        var countdown = _sleepState == SleepState.CountingDown;
        if (countdown && (busy || TaskQueue.Instance.StartCount != _tasksAtCountdown))
        {
            SetSleepState(SleepState.Off);
            return;
        }
        if (!busy && _sleepState == SleepState.Armed)
        {
            SetSleepState(SleepState.CountingDown);
            return;
        }

        var enabled = _sleepState != SleepState.Off;
        var available = _tasksBusy || _chat.HasUnattendedWork;
        _power.KeepAwake(available && (_preferences.PreventSleepWhileBusy || enabled));
        var awake = _power.IsKeepingAwake;
        _chatPanel?.SetAwakeIndicator(awake);
        SleepButton.IsVisible = available || enabled;
        SleepButton.Classes.Set("awake", !enabled && awake);
        SleepButton.Classes.Set("armed", enabled);
        SleepLabel.IsVisible = enabled;
        SleepFooter.IsVisible = SleepButton.IsVisible;
        SleepCheck.IsChecked = enabled;
        if (!SleepButton.IsVisible) return;
        SleepSessions.IsVisible = _chat.HasWorkToFinish;
        var tip = HubStrings.Get(enabled ? "CancelSleep" : awake ? "KeepingAwakeHint" : "SleepWhenDone");
        AutomationProperties.SetName(SleepButton, tip);
        ToolTip.SetTip(SleepButton, tip);
        if (countdown) RenderCountdown();
        else SleepLabel.Text = HubStrings.Get("SleepWhenDone");
    }

    private void RenderCountdown()
    {
        var seconds = Math.Clamp((_sleepDeadline - Environment.TickCount64 + 999) / 1000, 0, CountdownSeconds);
        SleepLabel.Text = string.Format(HubStrings.Get("SleepSeconds"), seconds);
        var message = HubStrings.Get("SleepCountdown").Split("{0}");
        var time = string.Format(HubStrings.Get("SleepCountdownTime"), seconds.ToString().PadLeft(2, '\u2007'));
        SleepMessage.Inlines = new InlineCollection
        {
            new Run(message[0]), new Run(time) { FontWeight = FontWeight.Bold }, new Run(message[1])
        };
        SleepProgress.Value = 100d * seconds / CountdownSeconds;
    }

    private async Task SleepNowAsync()
    {
        if (_power is not { } power || _sleepState != SleepState.CountingDown || !_sleepTimer.IsEnabled) return;
        _sleepTimer.Stop();
        SleepNow.IsEnabled = false;
        var deadline = _sleepDeadline;
        bool StillWaiting() => _sleepState == SleepState.CountingDown && deadline == _sleepDeadline;
        try
        {
            await power.PendingAcquisition.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException ex)
        {
            if (!StillWaiting()) return;
            SetSleepState(SleepState.Off);
            ReportFailure(ex);
            return;
        }
        if (!StillWaiting()) return;
        SyncSleep(); // Recheck new work and approvals after the pending assertion was released.
        if (_sleepState != SleepState.CountingDown) return;
        SetSleepState(SleepState.Off);
        try { await power.SleepAsync(); }
        catch (Exception ex) { ReportFailure(ex); }

        void ReportFailure(Exception ex)
        {
            if (_power is not null) ShowFeedback(UserFeedback.Error(
                string.Format(HubStrings.Get("SleepFailed"), ex.Message), "sleep-failed"));
        }
    }

    internal void StopSleep()
    {
        if (_power is null) return;
        _power.Dispose();
        _power = null;
        SetSleepState(SleepState.Off);
    }
}
