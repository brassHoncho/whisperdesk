using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private const string NativeLicensePublicKey = """
-----BEGIN PUBLIC KEY-----
MCowBQYDK2VwAyEAMUgNp15OVwOZySe4UEAzYQPryPQiyBBFxrLA9ApZBdM=
-----END PUBLIC KEY-----
""";

    private readonly LegacyFingerprintAcquisition _nativeLicenseAcquisition;
    private readonly NativeLicenseStore _nativeLicenseStore;
    private readonly NativeLicenseOperations _nativeLicenseOperations;
    private ContentDialog? _licenseRemovalDialog;
    private string _licenseBusyStatus = "Checking saved license locally…";

    private static (LegacyFingerprintAcquisition Acquisition, NativeLicenseStore Store, NativeLicenseOperations Operations)
        CreateNativeLicenseComposition(
            NativeStore store,
            TerminalOperations lifetime,
            SemaphoreSlim dataGate,
            Func<bool> externalAdmission)
    {
        var acquisition = LegacyFingerprintAcquisition.CreateWindows();
        var service = NativeLicenseStore.CreateWindows(
            store,
            new OfflineLicenseVerifier(NativeLicensePublicKey),
            acquisition);
        return (acquisition, service, new NativeLicenseOperations(service, lifetime, dataGate, externalAdmission));
    }

    private bool NativeLicenseAdmissionAvailable() =>
        _startupSucceeded && !_loading && !_terminal && !_dataBusy && ExistingOperationModalAdmissionAvailable();

    private async void CheckNativeLicense_Click(object sender, RoutedEventArgs e)
    {
        var localDate = DateOnly.FromDateTime(DateTime.Now);
        _licenseBusyStatus = "Checking saved license locally…";
        var pending = _nativeLicenseOperations.ReadAsync(localDate);
        RefreshLicenseControls();
        try
        {
            var outcome = await pending;
            RenderLicenseOutcome(outcome);
        }
        catch (Exception error) when (IsRoutineLicenseUiFailure(error))
        {
            RenderLicenseRoutineFailure();
        }
        finally
        {
            if (!_terminal) RefreshLicenseControls();
        }
    }

    private async void StoreNativeLicense_Click(object sender, RoutedEventArgs e)
    {
        var localDate = DateOnly.FromDateTime(DateTime.Now);
        var code = NativeLicenseCodeBox.Password;
        _licenseBusyStatus = "Saving the bound license locally…";
        var pending = _nativeLicenseOperations.StoreAsync(code, localDate);
        RefreshLicenseControls();
        try
        {
            var outcome = await pending;
            RenderLicenseOutcome(outcome);
        }
        catch (Exception error) when (IsRoutineLicenseUiFailure(error))
        {
            RenderLicenseRoutineFailure();
        }
        finally
        {
            ClearNativeLicenseEntry();
            if (!_terminal) RefreshLicenseControls();
        }
    }

    private async void RemoveNativeLicense_Click(object sender, RoutedEventArgs e)
    {
        _licenseBusyStatus = "Waiting for confirmation to remove the native saved copy…";
        var pending = _nativeLicenseOperations.RemoveAsync(ConfirmNativeLicenseRemovalAsync);
        RefreshLicenseControls();
        try
        {
            var outcome = await pending;
            RenderLicenseOutcome(outcome);
        }
        catch (Exception error) when (IsRoutineLicenseUiFailure(error))
        {
            RenderLicenseRoutineFailure();
        }
        finally
        {
            if (!_terminal) RefreshLicenseControls();
        }
    }

    private async Task<bool> ConfirmNativeLicenseRemovalAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Remove the native saved license copy?",
            Content = new TextBlock
            {
                Text = "This removes only the native license copy saved on this device. It does not revoke a server seat, cancel a purchase, or remove a legacy-app license.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Remove saved copy",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        _licenseRemovalDialog = dialog;
        try
        {
            return await ShowOwnedDialogAsync(dialog) == ContentDialogResult.Primary;
        }
        finally
        {
            if (ReferenceEquals(_licenseRemovalDialog, dialog)) _licenseRemovalDialog = null;
        }
    }

    private void CancelNativeLicense_Click(object sender, RoutedEventArgs e)
    {
        _nativeLicenseOperations.Cancel();
        ClearNativeLicenseEntry();
        _licenseRemovalDialog?.Hide();
        RefreshLicenseControls();
    }

    private void RefreshLicenseControls()
    {
        if (_terminal || _nativeLicenseOperations is null || NativeLicenseCodeBox is null) return;
        var busy = _nativeLicenseOperations.IsBusy;
        var cancelling = _nativeLicenseOperations.IsCancellationRequested;
        var canStart = _nativeLicenseOperations.CanStart;
        NativeLicenseCodeBox.IsEnabled = canStart;
        CheckNativeLicenseButton.IsEnabled = canStart;
        StoreNativeLicenseButton.IsEnabled = canStart;
        RemoveNativeLicenseButton.IsEnabled = canStart;
        CancelNativeLicenseButton.IsEnabled = busy && !cancelling;
        if (busy)
        {
            NativeLicenseStatusText.Text = cancelling
                ? NativeLicensePresentation.DescribeBusy(true)
                : _licenseBusyStatus;
        }
    }

    private void RenderLicenseOutcome(NativeLicenseOperationOutcome outcome)
    {
        if (_terminal || outcome.Kind == NativeLicenseOperationKind.Suppressed) return;
        NativeLicenseStatusText.Text = NativeLicensePresentation.Describe(outcome);
    }

    private void RenderLicenseRoutineFailure()
    {
        if (!_terminal) NativeLicenseStatusText.Text = "The local license action could not complete. Try again.";
    }

    private void ClearNativeLicenseEntry()
    {
        if (NativeLicenseCodeBox is not null) NativeLicenseCodeBox.Password = string.Empty;
    }

    private static bool IsRoutineLicenseUiFailure(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
}
