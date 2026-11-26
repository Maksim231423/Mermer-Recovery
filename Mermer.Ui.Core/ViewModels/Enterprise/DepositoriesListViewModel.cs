using MvvmCross.Core.Navigation;
using MvvmCross.Platform;
using MvvmCross.Plugins.Messenger;
using Mermer.Authorization.Services;
using Mermer.Enterprise.Models;
using Mermer.Ui.Core.Helpers;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Enterprise;

public class DepositoriesListViewModel : ListViewModel<Depository>
{
    private readonly ILoginService _loginService;

    public DepositoriesListViewModel(
        IRepository<Depository> depositoriesRepository,
        IListAuthorizer<Depository> authorizer,
        Reference<Office> officesReference,
        IMvxMessenger messenger,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService,
        ILoginService loginService = null)
        : base(depositoriesRepository, authorizer, messenger, navigationService, userInteractionService)
    {
        this.Offices = officesReference;

        if (loginService != null)
        {
            this._loginService = loginService;
        }
        else
        {
            try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
        }
    }

    public Reference<Office> Offices { get; set; }

    protected override async Task PreLoad()
    {
        await Task.WhenAll(base.PreLoad(), this.Offices.Initialize());
        this.FilterOffices();
    }

    protected override async Task PostLoad()
    {
        await base.PostLoad();
        this.FilterOffices();
    }

    private void FilterOffices()
    {
        if (this.Offices != null)
        {
            this.Offices.Filter = o => !o.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, o.Id);
            this.Offices.RaisePropertyChanged("List");
        }
    }

    protected override async Task OnLoad()
    {
        await base.OnLoad();

        // Отсекаем кассы, к которым у пользователя нет прав на чтение
        if (this.List != null && this._loginService?.Session != null && !this._loginService.Session.IsAdmin && this._loginService.Session.Accounts != null)
        {
            var filtered = this.List
                .Where(d => AccountSecurityHelper.CanRead(this._loginService, d.Id))
                .ToList();

            this.List = new ObservableCollection<Depository>(filtered);
        }
    }
}