using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MFAAvalonia.Helper;
using SukiUI.Controls;
using System;
using System.Threading.Tasks;

namespace MFAAvalonia.Views.Windows;

public partial class ExtensionDisclaimerWindow : SukiWindow
{
    private const int AgreeDelaySeconds = 3;
    private int _secondsRemaining = AgreeDelaySeconds;
    private DispatcherTimer? _countdownTimer;

    public ExtensionDisclaimerWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
        Closed += OnClosed;
        UpdateAgreeButton();
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        _secondsRemaining = AgreeDelaySeconds;
        UpdateAgreeButton();

        _countdownTimer?.Stop();
        _countdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _countdownTimer.Tick += OnCountdownTick;
        _countdownTimer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_countdownTimer != null)
        {
            _countdownTimer.Stop();
            _countdownTimer.Tick -= OnCountdownTick;
            _countdownTimer = null;
        }
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        if (_secondsRemaining > 0)
            _secondsRemaining--;
        if (_secondsRemaining <= 0)
        {
            _secondsRemaining = 0;
            if (_countdownTimer != null)
            {
                _countdownTimer.Stop();
                _countdownTimer.Tick -= OnCountdownTick;
                _countdownTimer = null;
            }
        }
        UpdateAgreeButton();
    }

    private void UpdateAgreeButton()
    {
        if (AgreeButton == null)
            return;

        var waiting = _secondsRemaining > 0;
        AgreeButton.IsEnabled = !waiting;
        AgreeButton.Content = waiting ? $"同意并继续（{_secondsRemaining} 秒后可点）" : "同意并继续";

        if (AgreeHint != null)
        {
            AgreeHint.Text = waiting
                ? $"请仔细阅读以上说明，{_secondsRemaining} 秒后才能点击“同意并继续”。"
                : "已可确认；点击“同意并继续”表示你已阅读、理解并同意以上内容。";
        }
    }

    private void Agree_Click(object sender, RoutedEventArgs e)
    {
        // 双重保护：倒计时未结束时即使收到点击事件也不接受
        if (_secondsRemaining > 0)
            return;
        Close(true);
    }

    private void Decline_Click(object sender, RoutedEventArgs e) => Close(false);

    public static async Task<bool> ShowAsync(Window? owner = null)
    {
        var dialogTask = await DispatcherHelper.RunOnMainThreadAsync(() =>
        {
            var window = new ExtensionDisclaimerWindow();
            return window.ShowDialog<bool>(owner ?? Instances.RootView);
        });
        return await dialogTask;
    }
}
