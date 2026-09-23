namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _paletteApplyReserved;
    internal bool PaletteInsertionAllowed => PaletteAvailable && !_insertionEngineeringPreview && !_outputSaving &&
        !_preStartBusy && !_sessions.Snapshot.Busy && _audioPath is null && !_modelBusy &&
        (_recorderGate.CurrentCount != 0 || _paletteApplyReserved) && _grammarInsertion.OutputInsertionReady;
    internal ushort PaletteInvocationKey => checked((ushort)_committedPaletteShortcut.Chord.VirtualKey);

    internal bool ReservePaletteApply()
    {
        if (!PaletteInsertionAllowed || _paletteApplyReserved || !_recorderGate.Wait(0)) return false;
        _paletteApplyReserved = true;
        RefreshReciprocalAdmissionControls();
        return true;
    }

    internal void ReleasePaletteApply()
    {
        if (!_paletteApplyReserved) return;
        _paletteApplyReserved = false;
        _recorderGate.Release();
        if (!_terminal) RefreshReciprocalAdmissionControls();
    }
}
