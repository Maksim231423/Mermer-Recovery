// Decompiled with JetBrains decompiler
// Type: Mermer.Ui.Core.ViewModels.CRM.PartnerTransfersListViewModel
// Assembly: Mermer.Ui.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: DC92D011-8413-44AC-9F10-F866D891CF66
// Assembly location: C:\Users\Admin\AppData\Local\Temp\Bofyhol\f9d7aa10a6\lib\net45\Mermer.Ui.Core.dll

using MvvmCross.Core.Navigation;
using MvvmCross.Plugins.Messenger;
using Mermer.CRM.Models;
using Mermer.Enterprise.Models;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Common;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Mvvm.Services;
using System.Threading.Tasks;
using Mermer.Authorization.Services;
using MvvmCross.Platform;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.CRM;

public class PartnerTransfersListViewModel : TransactionsListViewModel<PartnerTransfer>
{
  public PartnerTransfersListViewModel(
    IMvxMessenger messenger,
    Reference<Office> offices,
    Reference<Partner> partners,
    IRepository<PartnerTransfer> repository,
    IListAuthorizer<PartnerTransfer> authorizer,
    IMvxNavigationService navigationService,
    IUserInteractionService userInteractionService)
    : base(repository, authorizer, messenger, navigationService, userInteractionService)
  {
    this.Offices = offices;
    this.Partners = partners;
  }

  public Reference<Partner> Partners { get; set; }

  public Reference<Office> Offices { get; }

    protected override async Task PreLoad()
    {
        await Task.WhenAll(base.PreLoad(), this.Partners.Initialize(), this.Offices.Initialize());

        ILoginService loginService = null;
        try { loginService = Mvx.Resolve<ILoginService>(); } catch { }

        this.Offices.Filter = o => !o.IsDisabled && AccountSecurityHelper.CanRead(loginService, o.Id);
        this.Offices?.RaisePropertyChanged("List");
    }
}
