// Decompiled with JetBrains decompiler
// Type: Mermer.Ui.Core.ViewModels.Finance.DailyRegistery.DailyFundsRegisteriesListViewModel
// Assembly: Mermer.Ui.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: DC92D011-8413-44AC-9F10-F866D891CF66
// Assembly location: C:\Users\Admin\AppData\Local\Temp\Bofyhol\f9d7aa10a6\lib\net45\Mermer.Ui.Core.dll

using MvvmCross.Core.Navigation;
using MvvmCross.Plugins.Messenger;
using Mermer.Enterprise.Models;
using Mermer.Finance.DailyRegistery.Models;
using Mermer.Finance.DailyRegistery.Services;
using Mermer.FundsManagement.Models;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Transactions;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Mvvm.Services;
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using System.Linq;
using Mermer.Authorization.Services;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Finance.DailyRegistery;

public class DailyFundsRegisteriesListViewModel : 
  FundsTransactionsListViewModel<DailyFundsRegistery, DailyFundsRegisteryLine>
{
  private readonly IReadOnlyListAuthorizer<FundsBalance> _balanceAuthorizer;
  private bool _canViewBalance;
    private readonly ILoginService _loginService;
    public DailyFundsRegisteriesListViewModel(
    IMvxMessenger messenger,
    Reference<Depository> depositories,
    IDailyFundsRegisteriesRepository repository,
    IListAuthorizer<DailyFundsRegistery> authorizer,
    IReadOnlyListAuthorizer<FundsBalance> balanceAuthorizer,
    IMvxNavigationService navigationService,
    IUserInteractionService userInteractionService,
    ILoginService loginService)
    : base(messenger, (IRepository<DailyFundsRegistery>)repository, authorizer, depositories, navigationService, userInteractionService)
    {
        this._balanceAuthorizer = balanceAuthorizer;
        this._loginService = loginService;
    }

    public bool CanViewBalance
  {
    get => this._canViewBalance;
    set => this.SetProperty<bool>(ref this._canViewBalance, value, nameof (CanViewBalance));
  }

  protected override Task PreLoad()
  {
    try
    {
      this.CanViewBalance = false;
      this._balanceAuthorizer.Authorize();
      this.CanViewBalance = true;
    }
    catch (Exception ex)
    {
    }
    return base.PreLoad();
  }

    protected override async Task PostLoad()
    {
        await base.PostLoad();

        if (this.Depositories != null)
        {
            this.Depositories.Filter = d => !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id);
            this.Depositories.RaisePropertyChanged("List");
        }
    }

    protected override async Task<IEnumerable<DailyFundsRegistery>> GetFilteredListAsync(ListFilter filter)
    {
        var raw = await ((IDailyFundsRegisteriesRepository)this.Repository).GetAsync(Array.Empty<Expression<Func<DailyFundsRegistery, bool>>>());
        return this.ApplySecurityFilter(raw);
    }

    protected override async Task<IEnumerable<DailyFundsRegistery>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var raw = await ((IDailyFundsRegisteriesRepository)this.Repository).GetAsync((Expression<Func<DailyFundsRegistery, bool>>)(x => x.Date >= from && x.Date < till));
        return this.ApplySecurityFilter(raw);
    }
}
