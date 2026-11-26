using MvvmCross.Core.Navigation;
using MvvmCross.Plugins.Messenger;
using Mermer.Authorization.Services;
using Mermer.Enterprise.Models;
using Mermer.Finance.Models;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Transactions;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Mvvm.Services;
using System.Threading.Tasks;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Finance;

public class FundsSlipsListViewModel : FundsTransactionsListViewModel<FundsSlip, FundsSlipLine>
{
    private readonly ILoginService _loginService;

    public FundsSlipsListViewModel(
        IMvxMessenger messenger,
        IRepository<FundsSlip> repository,
        IListAuthorizer<FundsSlip> authorizer,
        Reference<Depository> depositories,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService,
        ILoginService loginService)
        : base(messenger, repository, authorizer, depositories, navigationService, userInteractionService)
    {
        this._loginService = loginService;
    }

    protected override async Task PreLoad()
    {
        await base.PreLoad();

        // Фильтруем справочник касс: пользователь видит только кассы с правом Read/Operate
        if (this.Depositories != null)
        {
            this.Depositories.Filter = d => !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id);
            this.Depositories.RaisePropertyChanged("List");
        }
    }
}