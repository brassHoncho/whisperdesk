#if WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using Windows.Foundation;
using Windows.UI;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private Button? _voiceEditPreviewButton;
    private VoiceEditPreviewAdmission? _voiceEditPreviewAdmission;
    private VoiceEditPreviewDialogOwner? _voiceEditPreviewOwner;
    private Task? _voiceEditPreviewCloseTask;

    private void InitializeVoiceEditPreview()
    {
        var host = DictateContentHost;

        _voiceEditPreviewAdmission = new VoiceEditPreviewAdmission(
            _recorderGate,
            VoiceEditPreviewReciprocalConditionsAvailable);

        var button = new Button
        {
            Content = "Local edit preview (development)",
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = false,
            Padding = new Thickness(18, 10, 18, 10),
            Background = new SolidColorBrush(Color.FromArgb(0xff, 0xe6, 0xa2, 0x3c)),
            Foreground = new SolidColorBrush(Color.FromArgb(0xff, 0x1a, 0x12, 0x08))
        };
        AutomationProperties.SetName(button, "Open local edit development preview");
        button.Click += VoiceEditPreviewOpen_Click;
        host.Children.Add(button);
        _voiceEditPreviewButton = button;
    }

    private bool VoiceEditPreviewAdmissionAvailable() =>
        _voiceEditPreviewAdmission?.IsAvailableBeforeAcquire() ?? false;

    private bool VoiceEditPreviewReciprocalConditionsAvailable()
    {
        var tag = (Nav.SelectedItem as NavigationViewItem)?.Tag?.ToString();
        var snapshot = _sessions.Snapshot;
        return tag == "dictate" && _startupSucceeded && !_terminal && !_loading && !_dataBusy && !_modelBusy &&
            !_preStartBusy && !_retentionReviewBusy && !_rightCtrlInitializationPending && !_rightCtrlSaveBusy &&
            !_nativeLicenseOperations.IsBusy && _modelConsentOwner is null && _diagnosticOwner is null &&
            _ownedDialog is null && _voiceEditPreviewOwner is null && _audioPath is null &&
            _hotkey is { HasActiveGesture: false } &&
            snapshot.State is not (SessionState.Starting or SessionState.Recording or SessionState.Transcribing or SessionState.Cancelling) &&
            !snapshot.Busy && snapshot.Capture is null;
    }

    private void RefreshVoiceEditPreviewAdmission()
    {
        if (_voiceEditPreviewButton is not null)
            _voiceEditPreviewButton.IsEnabled = VoiceEditPreviewAdmissionAvailable();
    }

    private async void VoiceEditPreviewOpen_Click(object sender, RoutedEventArgs e)
    {
        using var handlerWork = _lifetime.Enter();
        if (handlerWork is null) return;
        var admission = _voiceEditPreviewAdmission;
        if (admission is null || !VoiceEditPreviewReservation.TryAcquire(
                _recorderGate,
                _lifetime,
                _rightCtrlInitializationPending,
                admission,
                out var reservation))
        {
            RefreshVoiceEditPreviewAdmission();
            return;
        }

        var owner = new VoiceEditPreviewDialogOwner(reservation);
        _voiceEditPreviewOwner = owner;
        SetConfigurationEnabled(false);
        RefreshRecorderActionAdmission();
        SetModelControls();
        RefreshReciprocalAdmissionControls();
        RefreshVoiceEditPreviewAdmission();

        try
        {
            BuildVoiceEditPreviewDialog(owner);
            _ownedDialog = owner.Dialog;
            RefreshReciprocalAdmissionControls();

            owner.SetupTask = reservation.StartSetup(static () =>
            {
                var composition = LocalEditDevelopmentPreview.Create(LocalEditPreviewBuild.CreateDescriptor());
                return Task.FromResult(new VoiceEditPreviewFlow(
                    composition.Provider,
                    composition.Model,
                    composition
#if WHISPERDESK_VOICE_EDIT_TARGET_ENGINEERING_PREVIEW
                    , CreateVoiceEditTargetAsync
#endif
                    ));
            });
            owner.Flow = await owner.SetupTask;
            if (_terminal || owner.IsClosing || !ReferenceEquals(_voiceEditPreviewOwner, owner))
                return;

            owner.IsVisible = true;
            RefreshVoiceEditPreviewDialog(owner);
            owner.ShowTask = reservation.StartShow(async () =>
            {
                await owner.Dialog!.ShowAsync();
            });
            await owner.ShowTask;
        }
        catch
        {
            if (!_terminal && ReferenceEquals(_voiceEditPreviewOwner, owner))
            {
                if (owner.StatusText is not null)
                    owner.StatusText.Text = "Local preview unavailable. No text was copied.";
                StateText.Text = "Local edit development preview unavailable.";
            }
        }
        finally
        {
            var close = BeginVoiceEditPreviewClose(owner, hide: false);
            try
            {
                await close;
                FinalizeVoiceEditPreviewOwner(owner);
            }
            catch
            {
                if (!_terminal && ReferenceEquals(_voiceEditPreviewOwner, owner))
                    StateText.Text = "Local edit preview cleanup did not finish. Close WhisperDesk to retry shutdown.";
            }
        }
    }

    private void BuildVoiceEditPreviewDialog(VoiceEditPreviewDialogOwner owner)
    {
        var source = new TextBox
        {
            Header = "Source text (up to 16 KiB UTF-8)",
            PlaceholderText = "Enter text to edit.",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 120,
            MaxHeight = 220,
            MaxLength = 16_384
        };
        var instruction = new TextBox
        {
            Header = "Edit instruction (up to 4 KiB UTF-8)",
            PlaceholderText = "Describe the edit.",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 72,
            MaxHeight = 140,
            MaxLength = 4_096
        };
        var generate = new Button
        {
            Content = "Generate preview",
            Background = new SolidColorBrush(Color.FromArgb(0xff, 0xe6, 0xa2, 0x3c)),
            Foreground = new SolidColorBrush(Color.FromArgb(0xff, 0x1a, 0x12, 0x08))
        };
        var cancel = new Button { Content = "Cancel", IsEnabled = true };
        var copy = new Button { Content = "Copy preview", IsEnabled = false };
        var status = new TextBlock
        {
            Text = "Enter source text and an instruction, then select Generate preview.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(0xff, 0xd4, 0xcd, 0xc5))
        };
        var candidate = new TextBox
        {
            Header = "Preview candidate",
            PlaceholderText = "A successful local preview appears here.",
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 120,
            MaxHeight = 220
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        actions.Children.Add(generate);
        actions.Children.Add(cancel);
        actions.Children.Add(copy);
        var content = new StackPanel { Spacing = 12, MaxWidth = 660 };
        content.Children.Add(new TextBlock
        {
            Text = "Runs locally using the pinned development runtime. Copy the preview to use it.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(0xff, 0xf2, 0xb6, 0x57))
        });
#if WHISPERDESK_VOICE_EDIT_TARGET_ENGINEERING_PREVIEW
        source.IsReadOnly = true;
        source.Header = "Captured selection";
        source.PlaceholderText = "Start the temporary editor, select text there, then capture it here.";
        status.Text = "Start the temporary editor to begin. Closing this preview also closes that editor; copy any text you want to keep first.";
        var targetActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        owner.StartTargetButton = new Button { Content = "Start temporary editor", Tag = owner };
        owner.CaptureButton = new Button { Content = "Capture selection", Tag = owner, IsEnabled = false };
        owner.ApplyButton = new Button { Content = "Apply once", Tag = owner, IsEnabled = false };
        owner.UndoButton = new Button { Content = "Undo once", Tag = owner, IsEnabled = false };
        owner.StartTargetButton.Click += VoiceEditTargetStart_Click;
        owner.CaptureButton.Click += VoiceEditTargetCapture_Click;
        owner.ApplyButton.Click += VoiceEditTargetApply_Click;
        owner.UndoButton.Click += VoiceEditTargetUndo_Click;
        targetActions.Children.Add(owner.StartTargetButton);
        targetActions.Children.Add(owner.CaptureButton);
        content.Children.Add(targetActions);
        content.Children.Add(new TextBlock { Text = "Apply replaces only the captured selection in this temporary editor. Capture selection starts a new edit and discards the previous Undo.", TextWrapping = TextWrapping.Wrap });
        var targetEdits = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        targetEdits.Children.Add(owner.ApplyButton);
        targetEdits.Children.Add(owner.UndoButton);
        content.Children.Add(targetEdits);
#endif
        content.Children.Add(source);
        content.Children.Add(instruction);
        content.Children.Add(actions);
        content.Children.Add(status);
        content.Children.Add(candidate);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Local edit preview (development)",
            Content = new ScrollViewer
            {
                Content = content,
                MaxHeight = 650,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.None
        };

        owner.Attach(dialog, source, instruction, candidate, generate, cancel, copy, status);
        dialog.Tag = owner;
        source.Tag = instruction.Tag = generate.Tag = cancel.Tag = copy.Tag = owner;
        source.TextChanged += VoiceEditPreviewInput_TextChanged;
        instruction.TextChanged += VoiceEditPreviewInput_TextChanged;
        generate.Click += VoiceEditPreviewGenerate_Click;
        cancel.Click += VoiceEditPreviewCancel_Click;
        copy.Click += VoiceEditPreviewCopy_Click;
        dialog.Closing += VoiceEditPreviewDialog_Closing;
    }

    private async void VoiceEditPreviewGenerate_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || (sender as FrameworkElement)?.Tag is not VoiceEditPreviewDialogOwner owner ||
            !VoiceEditPreviewOwnerIsCurrent(owner) || owner.Flow is null) return;
        using var dialogWork = owner.Reservation.Operations.Enter();
        if (dialogWork is null) return;

        if (!owner.Flow.TryBeginGeneration(
                owner.Source!.Text,
                owner.Instruction!.Text,
                out var presentation))
        {
            RefreshVoiceEditPreviewDialog(owner);
            return;
        }

        owner.Identity = null;
        owner.Candidate!.Text = "";
        owner.CopyButton!.IsEnabled = false;
        owner.StatusText!.Text = "Checking the existing local runtime and generating a preview…";
        RefreshVoiceEditPreviewDialog(owner);
        VoiceEditPreviewGenerateOutcome outcome;
        try { outcome = await presentation.Completion; }
        catch { outcome = VoiceEditPreviewGenerateOutcome.Failed; }

        if (_terminal || !VoiceEditPreviewOwnerIsCurrent(owner)) return;
        if (!owner.Flow.IsCurrent(presentation))
        {
            if (!owner.Flow.IsGenerationPending && owner.StatusText!.Text == "Cancelling local preview…")
                owner.StatusText.Text = "Cleared. No text was copied.";
            RefreshVoiceEditPreviewDialog(owner);
            return;
        }

        if (outcome == VoiceEditPreviewGenerateOutcome.PreviewReady &&
            owner.Flow.TryGetDisplay(presentation, out var display))
        {
            owner.Identity = display.Identity;
            owner.Candidate.Text = display.Candidate;
            owner.StatusText.Text = owner.Flow.HasTargetCapability
                ? "Preview ready. Apply once replaces the captured selection, or use Copy preview."
                : "Preview ready. Select Copy preview to use it.";
        }
        else if (outcome == VoiceEditPreviewGenerateOutcome.Failed &&
                 owner.Flow.Snapshot.FailureReason == VoiceEditPreviewFailureReason.InvalidInput)
        {
            owner.StatusText.Text = "Enter source text and a separate edit instruction within the shown limits.";
        }
        else if (outcome != VoiceEditPreviewGenerateOutcome.Cancelled)
        {
            owner.StatusText.Text = "Local preview unavailable. No text was copied.";
        }
        RefreshVoiceEditPreviewDialog(owner);
    }

    private void VoiceEditPreviewInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || (sender as FrameworkElement)?.Tag is not VoiceEditPreviewDialogOwner owner ||
            owner.SuppressTextEvents || !VoiceEditPreviewOwnerIsCurrent(owner) || owner.Flow is null) return;
        using var dialogWork = owner.Reservation.Operations.Enter();
        if (dialogWork is null) return;
        owner.Flow.InvalidateInput();
        owner.Identity = null;
        owner.Candidate!.Text = "";
        owner.CopyButton!.IsEnabled = false;
        owner.StatusText!.Text = "Preview cleared. Select Generate preview to try again.";
        RefreshVoiceEditPreviewDialog(owner);
    }

    private async void VoiceEditPreviewCancel_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || (sender as FrameworkElement)?.Tag is not VoiceEditPreviewDialogOwner owner ||
            !VoiceEditPreviewOwnerIsCurrent(owner) || owner.Flow is null) return;
        using var dialogWork = owner.Reservation.Operations.Enter();
        if (dialogWork is null) return;
        if (owner.Flow.IsTargetPending) return;
        var pending = owner.Flow.IsGenerationPending;
        owner.Flow.Cancel();
        ClearVoiceEditPreviewText(owner);
        owner.StatusText!.Text = pending ? "Cancelling local preview…" : "Preview cleared.";
        RefreshVoiceEditPreviewDialog(owner);
        await owner.Flow.TargetOperationCompletion;
        RefreshVoiceEditPreviewDialog(owner);
    }

    private void VoiceEditPreviewCopy_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || (sender as FrameworkElement)?.Tag is not VoiceEditPreviewDialogOwner owner ||
            !VoiceEditPreviewOwnerIsCurrent(owner) || owner.Flow is null || owner.Identity is null) return;
        using var dialogWork = owner.Reservation.Operations.Enter();
        if (dialogWork is null) return;

        LocalClipboardWriteStatus? status = null;
        bool accepted;
        try { accepted = owner.Flow.TryCopy(owner.Identity, text => status = _clipboard.Write(text)); }
        catch { accepted = false; }
        if (!VoiceEditPreviewOwnerIsCurrent(owner)) return;
        owner.StatusText!.Text = !accepted || status is null
            ? "Generate a current preview before copying."
            : status switch
            {
                LocalClipboardWriteStatus.Copied =>
                    "Preview copied. Clipboard history and roaming are disabled for this copy.",
                LocalClipboardWriteStatus.Busy =>
                    "Clipboard busy. Try Copy preview again.",
                LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed =>
                    "Preview copied, but persistence after WhisperDesk closes is unconfirmed. Paste it before closing or try again.",
                _ => "Copy unavailable. Try Copy preview again."
            };
    }

#if WHISPERDESK_VOICE_EDIT_TARGET_ENGINEERING_PREVIEW
    private static async Task<IVoiceEditPreviewTarget> CreateVoiceEditTargetAsync()
    {
        var artifacts = await VoiceEditTargetBuild.OpenAsync();
        try { return new VoiceEditPreviewTarget(artifacts, await VoiceEditTargetClient.StartAsync(artifacts)); }
        catch { artifacts.Dispose(); throw; }
    }
#endif

    private async void VoiceEditTargetStart_Click(object sender, RoutedEventArgs e) =>
        await RunVoiceEditTargetActionAsync(sender, "start");
    private async void VoiceEditTargetCapture_Click(object sender, RoutedEventArgs e) =>
        await RunVoiceEditTargetActionAsync(sender, "capture");
    private async void VoiceEditTargetApply_Click(object sender, RoutedEventArgs e) =>
        await RunVoiceEditTargetActionAsync(sender, "apply");
    private async void VoiceEditTargetUndo_Click(object sender, RoutedEventArgs e) =>
        await RunVoiceEditTargetActionAsync(sender, "undo");

    private async Task RunVoiceEditTargetActionAsync(object sender, string action)
    {
        using var work = _lifetime.Enter();
        if (work is null || (sender as FrameworkElement)?.Tag is not VoiceEditPreviewDialogOwner owner ||
            !VoiceEditPreviewOwnerIsCurrent(owner) || owner.Flow is not { } flow || flow.IsTargetPending) return;
        using var dialogWork = owner.Reservation.Operations.Enter();
        if (dialogWork is null) return;

        var operation = action switch
        {
            "start" => flow.StartTargetAsync(),
            "capture" => flow.CaptureSelectionAsync(),
            "apply" when owner.Identity is not null => flow.ApplyAsync(owner.Identity),
            "undo" => flow.UndoAsync(),
            _ => Task.FromResult(VoiceEditTargetOutcome.Stale)
        };
        if (action == "capture")
        {
            owner.SuppressTextEvents = true;
            try { owner.Source!.Text = ""; owner.Candidate!.Text = ""; }
            finally { owner.SuppressTextEvents = false; }
            owner.Identity = null;
        }
        owner.StatusText!.Text = action switch
        {
            "start" => "Starting the temporary editor.", "capture" => "Capturing the selected text.",
            "apply" => "Applying the preview once.", _ => "Undoing the last applied edit once."
        };
        RefreshVoiceEditPreviewDialog(owner);
        var outcome = await operation;
        if (!VoiceEditPreviewOwnerIsCurrent(owner)) return;
        if (action == "capture" && outcome == VoiceEditTargetOutcome.Captured)
        {
            owner.SuppressTextEvents = true;
            try { owner.Source!.Text = flow.SelectedSource ?? ""; }
            finally { owner.SuppressTextEvents = false; }
        }
        owner.StatusText.Text = outcome switch
        {
            VoiceEditTargetOutcome.Captured => "Selection captured. Enter an instruction and generate a preview.",
            VoiceEditTargetOutcome.Applied => "Preview applied once. Undo once is available while the editor remains unchanged.",
            VoiceEditTargetOutcome.Undone => "Original selection restored. Capture a selection to start another edit.",
            VoiceEditTargetOutcome.NoSelection => "Select text in the temporary editor, then choose Capture selection.",
            VoiceEditTargetOutcome.Stale => "The selection or edit is no longer current. Capture a fresh selection.",
            VoiceEditTargetOutcome.Limit => "The selected text or replacement exceeds the supported limit.",
            VoiceEditTargetOutcome.Invalid => "This text or selection cannot be edited. Capture a fresh selection.",
            VoiceEditTargetOutcome.OutcomeUnknown => "The editor did not confirm the result. Inspect its text before doing anything else. This edit will not be retried. Copy preview remains available.",
            VoiceEditTargetOutcome.Revoked when action == "start" => "Temporary editor ready. Type or paste disposable text there, select a passage, then choose Capture selection here.",
            _ => "The temporary editor is unavailable. Copy any text you need before closing this preview."
        };
        RefreshVoiceEditPreviewDialog(owner);
        if (action == "start" && outcome == VoiceEditTargetOutcome.Revoked)
            _ = WatchVoiceEditTargetExitAsync(owner, flow);
    }

    private async Task WatchVoiceEditTargetExitAsync(VoiceEditPreviewDialogOwner owner, VoiceEditPreviewFlow flow)
    {
        try { await flow.TargetExited; }
        catch { }
        if (!VoiceEditPreviewOwnerIsCurrent(owner)) return;
        if (flow.LastTargetOutcome != VoiceEditTargetOutcome.OutcomeUnknown && !flow.IsTargetPending)
            owner.StatusText!.Text = "The temporary editor closed. Copy preview remains available. Close and reopen this preview to start a new editor.";
        RefreshVoiceEditPreviewDialog(owner);
    }

    private void VoiceEditPreviewDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        using var work = _lifetime.Enter();
        if (work is null || sender.Tag is not VoiceEditPreviewDialogOwner owner) return;
        using var dialogWork = owner.Reservation.Operations.Enter();
        if (dialogWork is not null) BeginVoiceEditPreviewClose(owner, hide: false);
    }

    private bool VoiceEditPreviewOwnerIsCurrent(VoiceEditPreviewDialogOwner owner) =>
        !_terminal && owner.IsVisible && !owner.IsClosing && ReferenceEquals(_voiceEditPreviewOwner, owner);

    private void RefreshVoiceEditPreviewDialog(VoiceEditPreviewDialogOwner owner)
    {
        if (!VoiceEditPreviewOwnerIsCurrent(owner) || owner.Flow is null) return;
        var pending = owner.Flow.IsGenerationPending;
        owner.GenerateButton!.IsEnabled = owner.Flow.CanGenerate(
            owner.Source!.Text,
            owner.Instruction!.Text);
        owner.CancelButton!.IsEnabled = !owner.Flow.IsTargetPending;
        owner.Instruction!.IsEnabled = !owner.Flow.IsTargetPending;
        owner.CopyButton!.IsEnabled = !pending && owner.Identity is not null;
        if (owner.StartTargetButton is not null) owner.StartTargetButton.IsEnabled = owner.Flow.CanStartTarget;
        if (owner.CaptureButton is not null) owner.CaptureButton.IsEnabled = owner.Flow.CanCaptureSelection;
        if (owner.ApplyButton is not null) owner.ApplyButton.IsEnabled = owner.Flow.CanApply(owner.Identity);
        if (owner.UndoButton is not null) owner.UndoButton.IsEnabled = owner.Flow.CanUndo;
    }

    private void ClearVoiceEditPreviewText(VoiceEditPreviewDialogOwner owner)
    {
        owner.SuppressTextEvents = true;
        try
        {
            if (owner.Source is not null) owner.Source.Text = "";
            if (owner.Instruction is not null) owner.Instruction.Text = "";
            if (owner.Candidate is not null) owner.Candidate.Text = "";
        }
        finally { owner.SuppressTextEvents = false; }
        owner.Identity = null;
        if (owner.CopyButton is not null) owner.CopyButton.IsEnabled = false;
    }

    private Task BeginVoiceEditPreviewClose(VoiceEditPreviewDialogOwner owner, bool hide)
    {
        if (!owner.IsClosing)
        {
            owner.IsClosing = true;
            owner.IsVisible = false;
            owner.Flow?.Cancel();
            ClearVoiceEditPreviewText(owner);
            if (owner.GenerateButton is not null) owner.GenerateButton.IsEnabled = false;
            if (owner.CancelButton is not null) owner.CancelButton.IsEnabled = false;
        }
        owner.CloseTask ??= owner.Reservation.CloseAsync();
        _voiceEditPreviewCloseTask = owner.CloseTask;
        if (hide)
        {
            try { owner.Dialog?.Hide(); }
            catch { }
        }
        return owner.CloseTask;
    }

    private void CloseVoiceEditPreviewForNavigation(string? acceptedTag)
    {
        if (acceptedTag == "dictate" || _voiceEditPreviewOwner is not { } owner) return;
        BeginVoiceEditPreviewClose(owner, hide: true);
    }

    private void BeginVoiceEditPreviewShutdown()
    {
        if (_voiceEditPreviewOwner is not { } owner) return;
        BeginVoiceEditPreviewClose(owner, hide: true);
    }

    private void FinalizeVoiceEditPreviewOwner(VoiceEditPreviewDialogOwner owner)
    {
        if (!ReferenceEquals(_voiceEditPreviewOwner, owner) || !owner.Reservation.SuccessfullyReleased) return;
        owner.Detach(
            VoiceEditPreviewInput_TextChanged,
            VoiceEditPreviewGenerate_Click,
            VoiceEditPreviewCancel_Click,
            VoiceEditPreviewCopy_Click,
            VoiceEditPreviewDialog_Closing);
        if (owner.StartTargetButton is not null) owner.StartTargetButton.Click -= VoiceEditTargetStart_Click;
        if (owner.CaptureButton is not null) owner.CaptureButton.Click -= VoiceEditTargetCapture_Click;
        if (owner.ApplyButton is not null) owner.ApplyButton.Click -= VoiceEditTargetApply_Click;
        if (owner.UndoButton is not null) owner.UndoButton.Click -= VoiceEditTargetUndo_Click;
        if (ReferenceEquals(_ownedDialog, owner.Dialog)) _ownedDialog = null;
        _voiceEditPreviewOwner = null;
        owner.ClearReferences();
        if (!_terminal)
        {
            SetConfigurationEnabled(true);
            RefreshRecorderActionAdmission();
            SetModelControls();
            RefreshReciprocalAdmissionControls();
            RefreshVoiceEditPreviewAdmission();
        }
    }

    private sealed class VoiceEditPreviewDialogOwner(VoiceEditPreviewReservation reservation)
    {
        internal VoiceEditPreviewReservation Reservation { get; } = reservation;
        internal ContentDialog? Dialog { get; private set; }
        internal TextBox? Source { get; private set; }
        internal TextBox? Instruction { get; private set; }
        internal TextBox? Candidate { get; private set; }
        internal Button? GenerateButton { get; private set; }
        internal Button? CancelButton { get; private set; }
        internal Button? CopyButton { get; private set; }
        internal Button? StartTargetButton { get; set; }
        internal Button? CaptureButton { get; set; }
        internal Button? ApplyButton { get; set; }
        internal Button? UndoButton { get; set; }
        internal TextBlock? StatusText { get; private set; }
        internal VoiceEditPreviewFlow? Flow { get; set; }
        internal VoiceEditPreviewIdentity? Identity { get; set; }
        internal Task<VoiceEditPreviewFlow>? SetupTask { get; set; }
        internal Task? ShowTask { get; set; }
        internal Task? CloseTask { get; set; }
        internal bool IsVisible { get; set; }
        internal bool IsClosing { get; set; }
        internal bool SuppressTextEvents { get; set; }

        internal void Attach(
            ContentDialog dialog,
            TextBox source,
            TextBox instruction,
            TextBox candidate,
            Button generate,
            Button cancel,
            Button copy,
            TextBlock status)
        {
            Dialog = dialog;
            Source = source;
            Instruction = instruction;
            Candidate = candidate;
            GenerateButton = generate;
            CancelButton = cancel;
            CopyButton = copy;
            StatusText = status;
        }

        internal void Detach(
            TextChangedEventHandler inputChanged,
            RoutedEventHandler generate,
            RoutedEventHandler cancel,
            RoutedEventHandler copy,
            TypedEventHandler<ContentDialog, ContentDialogClosingEventArgs> closing)
        {
            if (Source is not null) Source.TextChanged -= inputChanged;
            if (Instruction is not null) Instruction.TextChanged -= inputChanged;
            if (GenerateButton is not null) GenerateButton.Click -= generate;
            if (CancelButton is not null) CancelButton.Click -= cancel;
            if (CopyButton is not null) CopyButton.Click -= copy;
            if (Dialog is not null) Dialog.Closing -= closing;
        }

        internal void ClearReferences()
        {
            Dialog = null;
            Source = null;
            Instruction = null;
            Candidate = null;
            GenerateButton = null;
            CancelButton = null;
            CopyButton = null;
            StartTargetButton = CaptureButton = ApplyButton = UndoButton = null;
            StatusText = null;
            Flow = null;
            Identity = null;
            SetupTask = null;
            ShowTask = null;
        }
    }
}
#endif
