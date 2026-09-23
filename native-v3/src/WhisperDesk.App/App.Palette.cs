using WhisperDesk.Windows;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public partial class App
{
    private ClipboardPaletteFlow? _palette;
    private ClipboardPaletteWindow? _paletteWindow;
    private bool _paletteRenderingFailed;
    private Exception? _paletteShutdownError;
    private string? _paletteFailureMessage;
    private PaletteInsertionSession? _paletteInsertion;
    private Task _paletteRetirement = Task.CompletedTask;
    private bool _paletteOpening, _paletteApplying;
    private long _paletteOpeningRevision;
    private string _paletteApplyResult = "";
    private bool PaletteInsertionAllowed => PaletteAvailable && (_window as MainWindow)?.SettingsPage?.PaletteInsertionAllowed == true;
    private bool PaletteAvailable => Session is { Lifetime.IsClosing: false } &&
        (_window as MainWindow)?.SettingsPage?.PaletteAvailable == true;

    private async Task OpenPaletteAsync(bool fromShortcut = false)
    {
        if (!PaletteAvailable || _paletteOpening || _paletteApplying) return;
        if (_paletteRenderingFailed)
        {
            ShowTrayAttention(_paletteFailureMessage ?? "Restart WhisperDesk to reopen the clipboard palette.");
            return;
        }
        if (_palette is { Snapshot.Open: true } && _paletteWindow is not null)
        {
            _paletteWindow.ShowPalette();
            return;
        }
        // Read the invocation identity before any retirement/startup await. The
        // helper is constrained to this control; it cannot capture a later app.
        var expected = fromShortcut && PaletteInsertionAllowed ? PaletteInvocationTarget.TryRead() : null;
        var revision = ++_paletteOpeningRevision;
        _paletteOpening = true;
        try
        {
            try { await RetirePaletteInsertionAsync(); }
            catch (Exception error) { RecordPaletteCleanupFailure(error); }
            if (revision != _paletteOpeningRevision || !PaletteAvailable) return;
            if (expected is not null && PaletteInsertionAllowed && _paletteShutdownError is null)
            {
                var owner = PaletteInsertionSession.CreateProduction();
                _paletteInsertion = owner;
                try
                {
                    var key = ((_window as MainWindow)!.SettingsPage!).PaletteInvocationKey;
                    var captured = await owner.CaptureAsync(expected, [key]);
                    if (revision != _paletteOpeningRevision || !PaletteInsertionAllowed || PaletteInvocationTarget.TryRead() != expected)
                    { owner.Cancel(); return; }
                    if (!captured) owner.Cancel();
                }
                catch
                {
                    owner.Cancel();
                    if (revision != _paletteOpeningRevision || !PaletteAvailable || PaletteInvocationTarget.TryRead() != expected) return;
                }
            }
            if (_paletteInsertion is { Ready: false })
            {
                try { await RetirePaletteInsertionAsync(); }
                catch (Exception error) { RecordPaletteCleanupFailure(error); }
            }
            if (revision != _paletteOpeningRevision || !PaletteAvailable ||
                (expected is not null && PaletteInvocationTarget.TryRead() != expected)) return;
            var session = Session!;
            if (_palette is null)
            {
                var clipboard = new LocalClipboardWriter(session.Lifetime);
                _palette = new(session.Lifetime, session.DataGate, () => PaletteAvailable,
                    (search, token) => session.Store.ListPaletteEntriesAsync(search, ct: token),
                    (kind, id, token) => session.Store.GetPaletteEntryAsync(kind, id, token), clipboard.Write);
                _palette.Changed += RenderPalette;
            }
            _paletteWindow ??= new ClipboardPaletteWindow(SearchPalette, CopyPalette, DismissPalette, ApplyPalette);
            var pending = _palette.SearchAsync(_paletteWindow.SearchText, opening: true);
            if (_palette.Snapshot.Open) _paletteWindow.ShowPalette();
            await pending;
        }
        finally
        {
            _paletteOpening = false;
            if (_palette?.Snapshot.Open != true) RetireDismissedPalette();
            RenderPalette();
        }
    }

    private void RecordPaletteCleanupFailure(Exception error)
    {
        _paletteShutdownError = error;
        _paletteApplyResult = "Apply cleanup needs attention. Restart WhisperDesk; Copy remains available.";
    }

    internal async void InvokePaletteShortcut()
    {
        using var work = Session?.Lifetime.Enter();
        if (work is null || !PaletteAvailable || Session?.ShortcutsPaused == true) return;
        try { await OpenPaletteAsync(fromShortcut: true); }
        catch (Exception error) { FailPalette(error); }
    }

    internal void CancelPendingPaletteShortcut()
    {
        if (!_paletteOpening) return;
        _paletteOpeningRevision++;
        _paletteInsertion?.Cancel();
    }

    private async void SearchPalette(string search)
    {
        if (_paletteApplying) return;
        try { if (_palette is not null) await _palette.SearchAsync(search); }
        catch (Exception error) { FailPalette(error); }
    }

    private async void CopyPalette(WhisperDesk.Core.PaletteEntry entry)
    {
        if (_paletteApplying) return;
        _paletteApplyResult = "";
        try { if (_palette is not null) await _palette.CopyAsync(entry); }
        catch (Exception error) { FailPalette(error); }
    }

    private void RenderPalette()
    {
        if (_paletteRenderingFailed || _palette is null) return;
        try { _paletteWindow?.Render(_palette.Snapshot with
        {
            Busy = _palette.Snapshot.Busy || _paletteApplying,
            InteractionBlocked = _paletteApplying,
            CanApply = PaletteInsertionAllowed && _paletteInsertion?.Ready == true && !_paletteApplying,
            ApplyStatus = _paletteApplyResult.Length != 0 ? _paletteApplyResult : _paletteInsertion?.Ready == true
                ? "Apply sends the selected text to your original field. Enter copies."
                : "Apply unavailable here. Open with the palette shortcut from a supported field, with insertion enabled."
        }); }
        catch (Exception error) { FailPalette(error); }
    }

    private void FailPalette(Exception error)
    {
        _paletteRenderingFailed = true;
        _paletteFailureMessage = "The clipboard palette could not be displayed. Restart WhisperDesk to try again. " + error.Message;
        DismissPalette();
        try { _paletteWindow?.Close(); _paletteWindow = null; }
        catch { /* Keep the owner available for final shutdown cleanup. */ }
        ShowTrayAttention(_paletteFailureMessage);
    }

    internal void DismissPalette()
    {
        _paletteOpeningRevision++;
        _paletteInsertion?.Cancel();
        _palette?.Hide();
        // A current opening/Apply already owns its lease and retirement.
        if (!_paletteOpening && !_paletteApplying) RetireDismissedPalette();
    }

    private async void RetireDismissedPalette()
    {
        using var work = Session?.Lifetime.Enter();
        if (work is null) return;
        try { await RetirePaletteInsertionAsync(); }
        catch (Exception error) { RecordPaletteCleanupFailure(error); }
        finally { RenderPalette(); }
    }

    private async Task RetirePaletteInsertionAsync()
    {
        var owner = _paletteInsertion;
        if (owner is null) { await _paletteRetirement; return; }
        _paletteRetirement = owner.DisposeAsync().AsTask();
        await _paletteRetirement;
        if (ReferenceEquals(_paletteInsertion, owner)) _paletteInsertion = null;
    }

    internal void RefreshPaletteAdmission()
    {
        if (!PaletteAvailable) DismissPalette();
        else if (!PaletteInsertionAllowed && (_paletteOpening || _paletteInsertion is not null))
        {
            _paletteOpeningRevision++;
            _paletteInsertion?.Cancel();
            RenderPalette();
            if (!_paletteOpening && !_paletteApplying) RetireDismissedPalette();
        }
    }
    internal void BeginPaletteShutdown()
    {
        // Presentation/cancellation faults must never bypass recorder shutdown.
        try
        {
            (_window as MainWindow)?.SettingsPage?.ClearPaletteApplyResult();
            _paletteOpeningRevision++; _paletteInsertion?.Cancel(); _palette?.Close();
        }
        catch (Exception error) { _paletteShutdownError = error; }
    }
    internal async Task ClosePaletteWindowAsync()
    {
        await RetirePaletteInsertionAsync();
        _paletteWindow?.Close();
        _paletteWindow = null;
        if (_paletteShutdownError is { } error)
            throw new InvalidOperationException("Clipboard palette cleanup needs attention.", error);
    }

    private async void ApplyPalette(PaletteEntry entry)
    {
        using var work = Session?.Lifetime.Enter();
        var page = (_window as MainWindow)?.SettingsPage;
        var owner = _paletteInsertion;
        if (work is null || _paletteApplying || _palette is null || owner?.Ready != true ||
            !PaletteInsertionAllowed || page?.ReservePaletteApply() != true) return;
        _paletteApplying = true;
        page.ClearPaletteApplyResult(refresh: true);
        _paletteApplyResult = "";
        var attempted = false;
        var confirmed = false;
        InsertionOfferResult? offerResult = null;
        var offerThrew = false;
        var cleanupSucceeded = true;
        try
        {
            await _palette.ApplyAsync(entry, async (current, token) =>
            {
                if (!ReferenceEquals(_paletteInsertion, owner) || !PaletteInsertionAllowed || !owner.Ready)
                {
                    _paletteApplyResult = "Apply is no longer available. Copy remains available.";
                    return _paletteApplyResult;
                }
                using var cancel = token.Register(owner.Cancel);
                token.ThrowIfCancellationRequested();
                _paletteWindow!.HideForApply();
                attempted = true;
                _paletteApplyResult = "Could not confirm insertion. Check your app before trying again.";
                try
                {
                    var result = await owner.ApplyOnceAsync(current.Text);
                    offerResult = result;
                    confirmed = result is InsertionOfferAdmitted { Result: { Outcome: InsertionOutcome.ConfirmedByAdapterObservation } };
                    _paletteApplyResult = PaletteInsertionSession.Describe(result);
                }
                catch
                {
                    offerThrew = true;
                    throw;
                }
                return _paletteApplyResult;
            });
        }
        catch { _paletteApplyResult = attempted ? "Could not confirm insertion. Check your app before trying again." : "Apply did not start. Copy remains available."; }
        finally
        {
            try { await RetirePaletteInsertionAsync(); }
            catch (Exception error) { cleanupSucceeded = false; _paletteShutdownError = error; _paletteApplyResult += " Insertion cleanup needs attention."; }
            _paletteApplying = false;
            if (attempted) _palette.Hide();
            page.ReleasePaletteApply();
            if (attempted && !string.IsNullOrWhiteSpace(_paletteApplyResult))
            {
                var cleanConfirmed = attempted && confirmed && cleanupSucceeded;
                var hudResult = !cleanupSucceeded
                    ? "Apply cleanup needs attention. Restart WhisperDesk; Copy remains available."
                    : cleanConfirmed
                        ? "Applied to your original field."
                        : offerThrew
                            ? "Insertion unconfirmed. Check the field before trying again."
                            : offerResult is InsertionOfferRejected ||
                              offerResult is InsertionOfferAdmitted { Result: { Outcome: InsertionOutcome.RefusedBeforeDelivery } }
                                ? "Text was not inserted. Copy remains available."
                                : "Insertion unconfirmed. Check the field before trying again.";
                var duration = cleanConfirmed
                    ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(10);
                page.PublishPaletteApplyResult(hudResult, duration);
            }
            RenderPalette();
        }
    }
}
