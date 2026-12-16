using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MFAAvalonia.Helper;
using SukiUI.Controls;
using System;
using System.Threading.Tasks;

namespace MFAAvalonia.Views.Windows;

public partial class SpeedhackDisclaimerWindow : SukiWindow
{
    private const int AgreeDelaySeconds = 5;
    private int _secondsRemaining = AgreeDelaySeconds;
    private DispatcherTimer? _countdownTimer;

    public SpeedhackDisclaimerWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
        Closed += OnClosed;
        UpdateState();
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        _secondsRemaining = AgreeDelaySeconds;
        if (ConfirmInput != null)
            ConfirmInput.IsEnabled = false;
        UpdateState();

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
        UpdateState();
    }

    private void ConfirmInput_TextChanged(object? sender, TextChangedEventArgs e)
    {
        UpdateConfirmButton();
    }

    private static bool IsAcceptedText(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Equals("y", StringComparison.OrdinalIgnoreCase)
               || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
               || value == "同意上述条款";
    }

    private void UpdateState()
    {
        var waiting = _secondsRemaining > 0;
        if (ConfirmInput != null)
            ConfirmInput.IsEnabled = !waiting;

        if (CountdownHint != null)
        {
            CountdownHint.Text = waiting
                ? $"请仔细阅读以上风险告知，{_secondsRemaining} 秒后才能输入确认词。"
                : "倒计时结束：请输入 y、yes 或 同意上述条款，输入正确后即可点击“确认启用变速”。";
        }
        UpdateConfirmButton();
    }

    private void UpdateConfirmButton()
    {
        if (ConfirmButton == null)
            return;

        var ready = _secondsRemaining <= 0 && IsAcceptedText(ConfirmInput?.Text);
        ConfirmButton.IsEnabled = ready;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        // 双重保护：倒计时未结束或输入不匹配时不允许确认
        if (_secondsRemaining > 0 || !IsAcceptedText(ConfirmInput?.Text))
            return;
        Close(true);
    }

    private void Decline_Click(object sender, RoutedEventArgs e) => Close(false);

    public static async Task<bool> ShowAsync(Window? owner = null)
    {
        var dialogTask = await DispatcherHelper.RunOnMainThreadAsync(() =>
        {
            var window = new SpeedhackDisclaimerWindow();
            return window.ShowDialog<bool>(owner ?? Instances.RootView);
        });
        return await dialogTask;
    }
}
