using System.Reflection;
using System.Threading.Tasks;
using MvvmCross.Core.Navigation;
using MvvmCross.Plugins.Messenger;
using Mermer.Common.Settings;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using Mermer.Services;

#nullable disable
namespace Mermer.Ui.Core.ViewModels;

public class AboutViewModel : DialogViewModel
{
    private UpdateSettings _updateSettings;
    private readonly IConfigurator _configurator;
    private bool _checkForUpdates;
    private string _currentVersion;

    public AboutViewModel(
        IMvxMessenger messenger,
        IConfigurator configurator,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService)
        : base(messenger, navigationService, userInteractionService)
    {
        _configurator = configurator;
    }

    public string CurrentVersion
    {
        get => _currentVersion;
        set => SetProperty(ref _currentVersion, value);
    }

    public virtual bool CheckForUpdates
    {
        get => _checkForUpdates;
        set
        {
            if (!SetProperty(ref _checkForUpdates, value) || IsBusy)
                return;

            _updateSettings.CheckForUpdates = _checkForUpdates;
            _configurator.SetConfig(_updateSettings);
        }
    }

    protected override async Task OnLoad()
    {
        _updateSettings = _configurator.HasConfig<UpdateSettings>()
            ? _configurator.GetConfig<UpdateSettings>()
            : new UpdateSettings();

        CheckForUpdates = _updateSettings.CheckForUpdates;

        var version = Assembly.GetEntryAssembly()?.GetName().Version;
        CurrentVersion = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "1.0.0";

        await base.OnLoad();
    }
}