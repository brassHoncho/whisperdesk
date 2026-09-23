using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Input;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class RecorderHudView : UserControl
{
    private readonly RecorderWaveformState _waveform = new();
    private readonly Rectangle[] _bars = new Rectangle[RecorderWaveformState.Capacity];
    private readonly Style _neutralBarStyle;
    private readonly Style _liveBarStyle;
    private RecorderIndicatorCommand? _primaryCommand;
    private RecorderIndicatorCommand? _secondaryCommand;
    private RecorderIndicatorCommand? _pressedPrimary, _pressedSecondary;
    private bool _primaryPressed, _secondaryPressed;
    private bool _barsAreLive;

    internal RecorderHudView(Action<RecorderIndicatorCommand> invoke)
    {
        InitializeComponent();
        _neutralBarStyle = (Style)Resources["NeutralWaveBarStyle"];
        _liveBarStyle = (Style)Resources["LiveWaveBarStyle"];
        PrimaryButton.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) =>
        { _pressedPrimary = _primaryCommand; _primaryPressed = true; }), true);
        SecondaryButton.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) =>
        { _pressedSecondary = _secondaryCommand; _secondaryPressed = true; }), true);
        PrimaryButton.PointerCanceled += (_, _) => _primaryPressed = false;
        SecondaryButton.PointerCanceled += (_, _) => _secondaryPressed = false;
        PrimaryButton.Click += (_, _) =>
        { var command = _primaryPressed ? _pressedPrimary : _primaryCommand; _primaryPressed = false; Invoke(command); };
        SecondaryButton.Click += (_, _) =>
        { var command = _secondaryPressed ? _pressedSecondary : _secondaryCommand; _secondaryPressed = false; Invoke(command); };

        for (var index = 0; index < _bars.Length; index++)
        {
            var bar = new Rectangle { Style = _neutralBarStyle };
            _bars[index] = bar;
            WaveformPanel.Children.Add(bar);
        }

        _invoke = invoke;
    }

    private readonly Action<RecorderIndicatorCommand> _invoke;

    internal void Render(RecorderSnapshot snapshot, RecorderIndicatorState state)
    {
        Visibility = state.Visible ? Visibility.Visible : Visibility.Collapsed;

        if (!string.Equals(StateText.Text, state.Label, StringComparison.Ordinal))
        {
            StateText.Text = state.Label;
            AutomationProperties.SetName(StateText, state.Attention
                ? $"Recorder needs attention: {state.Label}"
                : $"Recorder state: {state.Label}");
            var peer = FrameworkElementAutomationPeer.FromElement(StateText)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(StateText);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        else
        {
            AutomationProperties.SetName(StateText, state.Attention
                ? $"Recorder needs attention: {state.Label}"
                : $"Recorder state: {state.Label}");
        }

        var isRecording = snapshot.State == SessionState.Recording;
        StateText.Style = isRecording ? (Style)Resources["ListeningLabelStyle"] : null;
        ElapsedText.Text = state.Elapsed;

        WaveformPanel.Visibility = state.ShowMeter ? Visibility.Visible : Visibility.Collapsed;
        if (_barsAreLive != isRecording)
        {
            _barsAreLive = isRecording;
            var style = isRecording ? _liveBarStyle : _neutralBarStyle;
            foreach (var bar in _bars)
                bar.Style = style;
        }

        var samples = _waveform.Update(snapshot);
        var leadingEmptyBars = _bars.Length - samples.Count;
        for (var index = 0; index < _bars.Length; index++)
        {
            var amplitude = index < leadingEmptyBars ? 0d : samples[index - leadingEmptyBars];
            _bars[index].Height = Math.Max(2d, 22d * amplitude);
        }

        _primaryCommand = state.Primary;
        PrimaryButton.Content = state.PrimaryLabel ?? string.Empty;
        PrimaryButton.Visibility = state.Primary is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(PrimaryButton, state.PrimaryLabel ?? string.Empty);

        _secondaryCommand = state.Secondary;
        SecondaryButton.Content = state.SecondaryLabel ?? string.Empty;
        SecondaryButton.Visibility = state.Secondary is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(SecondaryButton, state.SecondaryLabel ?? string.Empty);
    }

    private void Invoke(RecorderIndicatorCommand? command)
    {
        if (command is { } current)
            _invoke(current);
    }
}
