// Decompiled with JetBrains decompiler
// Type: Mermer.Ui.Core.ViewModels.Commerce.BillsListViewModel
// Assembly: Mermer.Ui.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: DC92D011-8413-44AC-9F10-F866D891CF66
// Assembly location: C:\Users\Admin\AppData\Local\Temp\Bofyhol\f9d7aa10a6\lib\net45\Mermer.Ui.Core.dll

using Mermer.Authorization.Enums;
using Mermer.Authorization.Services;
using Mermer.Commerce.Models;
using Mermer.Core.Authorization.Services;
using Mermer.CRM.Models;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Enterprise.Models;
using Mermer.Mvvm.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Transactions;
using MvvmCross.Core.Navigation;
using MvvmCross.Plugins.Messenger;
using System.Threading.Tasks;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Commerce;

public class BillsListViewModel : FundsTransactionsListViewModel<Bill, BillLine>
{
    private readonly ILoginService _loginService;

    public BillsListViewModel(
        IMvxMessenger messenger,
        IRepository<Bill> repository,
        IListAuthorizer<Bill> authorizer,
        Reference<Partner> partners,
        Reference<Depository> depositories,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService,
        ILoginService loginService)
        : base(messenger, repository, authorizer, depositories, navigationService, userInteractionService)
    {
        this.Partners = partners;
        this._loginService = loginService;
    }

    public Reference<Partner> Partners { get; }

    protected override async Task PreLoad()
    {
        await Task.WhenAll(base.PreLoad(), this.Partners.Initialize());

        this.Depositories.Filter = d => !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id);
        this.Depositories?.RaisePropertyChanged("List");
    }
}
