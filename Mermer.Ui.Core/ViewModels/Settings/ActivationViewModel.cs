using Mermer.Activations.Models;
using Mermer.Activations.Services;
using Mermer.Common.Settings;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using Mermer.Services;
using Mermer.Ui.Core.Services;
using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Platform;
using MvvmCross.Plugins.Messenger;
using System;
using System.Threading.Tasks;
using System.Windows.Input;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Settings;

public class ActivationViewModel : DialogViewModel
{
    private readonly IBinyatActivationService _activationService;
    private readonly IConfigurator _configurator;

    private string _note;
    private string _clientLicenseId;
    private ActivationStatus _clientActivationStatus;

    private string _serverLicenseId;
    private ActivationStatus _serverActivationStatus;

    private string _syncLicenseId;
    private ActivationStatus _syncActivationStatus;

    private bool _isVdsEnabled;
    private string _machineId;

    public bool IsVdsEnabled
    {
        get => _isVdsEnabled;
        set => SetProperty(ref _isVdsEnabled, value, nameof(IsVdsEnabled));
    }

    public string MachineId
    {
        get => _machineId;
        set => SetProperty(ref _machineId, value, nameof(MachineId));
    }

    public ActivationViewModel(
        IMvxMessenger messenger,
        IMvxNavigationService navigationService,
        IBinyatActivationService activationService,
        IUserInteractionService userInteractionService,
        IConfigurator configurator)
        : base(messenger, navigationService, userInteractionService)
    {
        _activationService = activationService ?? throw new Exception("Activation service cannot be null.");
        _configurator = configurator;
    }

    protected override async Task OnLoad()
    {
        await base.OnLoad();

        IsBusy = true;
        try
        {
            // 1. Считываем флаг Enable VDS из конфигуратора или системного реестра
            try
            {
                var connSettings = await _configurator.GetConfigAsync<ConnectionSettings>();
                IsVdsEnabled = connSettings?.AllowReporting ?? false;

                if (!IsVdsEnabled)
                {
                    using var regKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\MermerCS\Binyat_Postgres\ConnectionSettings");
                    if (regKey != null)
                    {
                        var val = regKey.GetValue("AllowReporting")?.ToString();
                        if (bool.TryParse(val, out bool regBool)) IsVdsEnabled = regBool;
                    }
                }
            }
            catch
            {
                IsVdsEnabled = false;
            }

            // 2. Получаем ТОТ ЖЕ MachineId, который используется при активации (IMachineIdProviderService)
            try
            {
                if (Mvx.CanResolve<IMachineIdProviderService>())
                {
                    var provider = Mvx.Resolve<IMachineIdProviderService>();
                    MachineId = await provider.GetUniqueIdAsync();
                }
                else
                {
                    MachineId = Environment.MachineName;
                }

                Note = $"{Environment.MachineName} - {Environment.UserName}";
            }
            catch
            {
                MachineId = Environment.MachineName;
                Note = MachineId;
            }

            // 3. Обновляем статусы лицензий напрямую из API
            await RefreshAllStatusesCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshAllStatusesCoreAsync()
    {
        _activationService.ResetCache();

        ClientActivationStatus = await _activationService.GetClientActiveDatesAsync();
        ServerActivationStatus = await _activationService.GetServerActiveDatesAsync();

        if (IsVdsEnabled)
        {
            SyncActivationStatus = await _activationService.GetSynchronizerActiveDatesAsync();
        }
    }

    public virtual string Note
    {
        get => _note;
        set => SetProperty(ref _note, value, nameof(Note));
    }

    // ==========================================
    // 1. CLIENT LICENSE
    // ==========================================

    public virtual string ClientLicenseId
    {
        get => _clientLicenseId;
        set => SetProperty(ref _clientLicenseId, value, nameof(ClientLicenseId));
    }

    public ActivationStatus ClientActivationStatus
    {
        get => _clientActivationStatus;
        set => SetProperty(ref _clientActivationStatus, value, nameof(ClientActivationStatus));
    }

    public ICommand UpdateClientStatusCommand =>
        new MvxAsyncCommand(OnUpdateClientStatusAsync, () => !IsBusy);

    private async Task OnUpdateClientStatusAsync()
    {
        IsBusy = true;
        try
        {
            await RefreshAllStatusesCoreAsync();
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand ActivateClientCommand =>
        new MvxAsyncCommand(OnActivateClientAsync, () => !IsBusy && !string.IsNullOrEmpty(ClientLicenseId));

    public virtual async Task OnActivateClientAsync()
    {
        IsBusy = true;
        try
        {
            await _activationService.ActivateClientAsync(ClientLicenseId, Note);
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Client license activated successfully.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Activation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand ReactivateClientCommand =>
        new MvxAsyncCommand(OnReactivateClientAsync, () => !IsBusy);

    private async Task OnReactivateClientAsync()
    {
        IsBusy = true;
        try
        {
            await _activationService.ReactivateClientAsync();
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Client license renewed successfully.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Reactivation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand DeactivateClientCommand =>
        new MvxAsyncCommand(OnDeactivateClientAsync, () => !IsBusy);

    private async Task OnDeactivateClientAsync()
    {
        IsBusy = true;
        try
        {
            await _activationService.DeactivateClientAsync();
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Client license deactivated.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Deactivation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ==========================================
    // 2. SERVER LICENSE
    // ==========================================

    public string ServerLicenseId
    {
        get => _serverLicenseId;
        set => SetProperty(ref _serverLicenseId, value, nameof(ServerLicenseId));
    }

    public ActivationStatus ServerActivationStatus
    {
        get => _serverActivationStatus;
        set => SetProperty(ref _serverActivationStatus, value, nameof(ServerActivationStatus));
    }

    public ICommand UpdateServerStatusCommand =>
        new MvxAsyncCommand(OnUpdateServerStatusAsync, () => !IsBusy);

    private async Task OnUpdateServerStatusAsync()
    {
        IsBusy = true;
        try
        {
            await RefreshAllStatusesCoreAsync();
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand ActivateServerCommand =>
        new MvxAsyncCommand(OnActivateServerAsync, () => !IsBusy && !string.IsNullOrEmpty(ServerLicenseId));

    public virtual async Task OnActivateServerAsync()
    {
        IsBusy = true;
        try
        {
            await _activationService.ActivateServerAsync(ServerLicenseId, Note);
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Server license activated successfully.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Activation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand ReactivateServerCommand =>
        new MvxAsyncCommand(OnReactivateServerAsync, () => !IsBusy);

    private async Task OnReactivateServerAsync()
    {
        IsBusy = true;
        try
        {
            await _activationService.ReactivateServerAsync();
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Server license renewed successfully.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Reactivation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand DeactivateServerCommand =>
        new MvxAsyncCommand(OnDeactivateServerAsync, () => !IsBusy);

    private async Task OnDeactivateServerAsync()
    {
        IsBusy = true;
        try
        {
            await _activationService.DeactivateServerAsync();
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Server license deactivated.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Deactivation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ==========================================
    // 3. SYNCHRONIZATION LICENSE
    // ==========================================

    public string SyncLicenseId
    {
        get => _syncLicenseId;
        set => SetProperty(ref _syncLicenseId, value, nameof(SyncLicenseId));
    }

    public ActivationStatus SyncActivationStatus
    {
        get => _syncActivationStatus;
        set => SetProperty(ref _syncActivationStatus, value, nameof(SyncActivationStatus));
    }

    public ICommand UpdateSyncStatusCommand =>
        new MvxAsyncCommand(OnUpdateSyncStatusAsync, () => !IsBusy && IsVdsEnabled);

    private async Task OnUpdateSyncStatusAsync()
    {
        if (!IsVdsEnabled) return;

        IsBusy = true;
        try
        {
            await RefreshAllStatusesCoreAsync();
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand ActivateSyncCommand =>
        new MvxAsyncCommand(OnActivateSyncAsync, () => !IsBusy && IsVdsEnabled && !string.IsNullOrEmpty(SyncLicenseId));

    public virtual async Task OnActivateSyncAsync()
    {
        if (!IsVdsEnabled) return;

        IsBusy = true;
        try
        {
            await _activationService.ActivateSynchronizerAsync(SyncLicenseId, Note);
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Synchronization license activated successfully.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Activation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand ReactivateSyncCommand =>
        new MvxAsyncCommand(OnReactivateSyncAsync, () => !IsBusy && IsVdsEnabled);

    private async Task OnReactivateSyncAsync()
    {
        if (!IsVdsEnabled) return;

        IsBusy = true;
        try
        {
            await _activationService.ReactivateSynchronizerAsync();
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Synchronization license renewed successfully.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Reactivation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ICommand DeactivateSyncCommand =>
        new MvxAsyncCommand(OnDeactivateSyncAsync, () => !IsBusy && IsVdsEnabled);

    private async Task OnDeactivateSyncAsync()
    {
        if (!IsVdsEnabled) return;

        IsBusy = true;
        try
        {
            await _activationService.DeactivateSynchronizerAsync();
            await RefreshAllStatusesCoreAsync();
            UserInteractionService.ShowMessage("Success", "Synchronization license deactivated.");
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowMessage("Deactivation Error", CleanErrorMessage(ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string CleanErrorMessage(string rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
            return "Failed to activate license. Please verify the provided license key.";

        var message = rawMessage;
        var colonIndex = message.IndexOf(':');
        if (colonIndex >= 0 && message.StartsWith("HTTP", StringComparison.OrdinalIgnoreCase))
        {
            message = message.Substring(colonIndex + 1);
        }

        return message.Trim(' ', '"', '\r', '\n');
    }
}