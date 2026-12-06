// Decompiled with JetBrains decompiler
// Type: Mermer.Ui.Core.ViewModels.Commerce.InvoicesWithPaymentInfoListViewModel
// Assembly: Mermer.Ui.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: DC92D011-8413-44AC-9F10-F866D891CF66
// Assembly location: C:\Users\Admin\AppData\Local\Temp\Bofyhol\f9d7aa10a6\lib\net45\Mermer.Ui.Core.dll

using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Plugins.Messenger;
using Mermer.Commerce.Models;
using Mermer.Commerce.Services;
using Mermer.Common.Settings;
using Mermer.CRM.Models;
using Mermer.Enterprise.Models;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Common;
using Mermer.Mvvm.Messages;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using Mermer.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using System.Windows.Input;
using Mermer.Authorization.Services;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Commerce;

public class InvoicesWithPaymentInfoListViewModel : 
  ListViewModelBaseWithFilterDate<InvoicePaymentInfo>
{
  private readonly IConfigurator _configurator;
  private readonly IInvoicesRepository _repository;
  private readonly MvxSubscriptionToken _messageToken;
  private string _partnerId;
  private string _officeId;
  private bool _initialized;
    private readonly ILoginService _loginService;

    public InvoicesWithPaymentInfoListViewModel(
    IMvxMessenger messenger,
    IConfigurator configurator,
    Reference<Office> offices,
    Reference<Partner> partners,
    IInvoicesRepository repository,
    IMvxNavigationService navigationService,
    IUserInteractionService userInteractionService,
    ILoginService loginService)
    : base(messenger, navigationService, userInteractionService)
  {
    this._repository = repository;
    this._configurator = configurator;
    this._loginService = loginService;
    this._messageToken = messenger.Subscribe<DocumentModified<Invoice>>((Action<DocumentModified<Invoice>>) (async m => await this.Initialize()), MvxReference.Strong);
    this.Offices = offices;
    this.Partners = partners;
  }

  public Reference<Office> Offices { get; }

  public Reference<Partner> Partners { get; }

  public override string SubCaption
  {
    get
    {
      System.Collections.Generic.List<string> stringList = new System.Collections.Generic.List<string>();
      if (!string.IsNullOrEmpty(this.OfficeId))
      {
        IEnumerable<Office> list = this.Offices.List;
        Office office = list != null ? list.SingleOrDefault<Office>((Func<Office, bool>) (x => x.Id == this.OfficeId)) : (Office) null;
        if (office != null)
          stringList.Add(office.Name);
      }
      if (!string.IsNullOrEmpty(this.PartnerId))
      {
        IEnumerable<Partner> list = this.Partners.List;
        Partner partner = list != null ? list.SingleOrDefault<Partner>((Func<Partner, bool>) (x => x.Id == this.PartnerId)) : (Partner) null;
        if (partner != null)
          stringList.Add(partner.Name);
      }
      return !stringList.Any<string>() ? base.SubCaption : string.Join(" | ", (IEnumerable<string>) stringList);
    }
  }

  public virtual string PartnerId
  {
    get => this._partnerId;
    set
    {
      if (this.SetProperty<string>(ref this._partnerId, value, nameof (PartnerId)) && !this.IsBusy)
        this.ReInitialize();
      this.RaisePropertyChanged<string>((Expression<Func<string>>) (() => this.SubCaption));
    }
  }

    public virtual string OfficeId
    {
        get => this._officeId;
        set
        {
            if (this.SetProperty<string>(ref this._officeId, value, nameof(OfficeId)) && !this.IsBusy)
                this.ReInitialize();
            this.RaisePropertyChanged<string>((Expression<Func<string>>)(() => this.SubCaption));
        }
    }

    // ДОБАВИТЬ ЭТО СВОЙСТВО:
    private string SafeOfficeId
    {
        get
        {
            if (!string.IsNullOrEmpty(this.OfficeId))
            {
                return AccountSecurityHelper.CanRead(this._loginService, this.OfficeId)
                    ? this.OfficeId
                    : "__NO_ACCESS__";
            }

            if (this._loginService?.Session == null || this._loginService.Session.IsAdmin)
                return null;

            var allowedOffices = this.Offices?.List?
                .Where(o => !o.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, o.Id))
                .Select(o => o.Id)
                .ToList();

            if (allowedOffices != null && allowedOffices.Count == 1)
                return allowedOffices[0];

            return null;
        }
    }



    private async void ReInitialize() => await this.Initialize();

    protected override async Task PreLoad()
    {
        await Task.WhenAll(base.PreLoad(), this.Partners.Initialize(), this.Offices.Initialize());

        // Фильтруем офисы по праву CanRead
        if (this.Offices != null)
        {
            this.Offices.Filter = o => !o.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, o.Id);
            this.Offices.RaisePropertyChanged("List");
        }

        if (!this._initialized)
        {
            string defaultOffice = this._configurator.GetConfig<AppSettings>().DefaultOfficeId;

            // Проверяем, есть ли доступ к дефолтному офису
            if (AccountSecurityHelper.CanRead(this._loginService, defaultOffice))
            {
                this.OfficeId = defaultOffice;
            }
            else
            {
                this.OfficeId = this.Offices?.List?.FirstOrDefault()?.Id;
            }

            this._initialized = true;
        }
    }

    private IEnumerable<InvoicePaymentInfo> ApplySecurityFilter(IEnumerable<InvoicePaymentInfo> items)
    {
        if (items == null) return Enumerable.Empty<InvoicePaymentInfo>();
        if (this._loginService?.Session == null || this._loginService.Session.IsAdmin || this._loginService.Session.Accounts == null)
            return items;

        return items.Where(x => string.IsNullOrEmpty(x.OfficeId) || AccountSecurityHelper.CanRead(this._loginService, x.OfficeId)).ToList();
    }

    protected override async Task<int> CountFilteredListByDateAsync(DateTime from, DateTime till)
    {
        // Не-админам всегда считаем через отфильтрованный список, исключая Merkez
        if (this._loginService?.Session == null || this._loginService.Session.IsAdmin)
            return await this._repository.CountPaymentInfoAsync(from, till, this.SafeOfficeId, this.PartnerId);

        var items = await this.GetFilteredListByDateAsync(from, till);
        return items?.Count() ?? 0;
    }

    protected override async Task<int> CountFilteredListAsync(ListFilter filter)
    {
        // Не-админам всегда считаем через отфильтрованный список, исключая Merkez
        if (this._loginService?.Session == null || this._loginService.Session.IsAdmin)
            return await this._repository.CountPaymentInfoAsync(DateTime.MinValue, DateTime.MaxValue, this.SafeOfficeId, this.PartnerId);

        var items = await this.GetFilteredListAsync(filter);
        return items?.Count() ?? 0;
    }

    protected override async Task<IEnumerable<InvoicePaymentInfo>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var items = await this._repository.GetPaymentInfoAsync(from, till, this.SafeOfficeId, this.PartnerId);
        return this.ApplySecurityFilter(items);
    }

    protected override async Task<IEnumerable<InvoicePaymentInfo>> GetFilteredListAsync(ListFilter filter)
    {
        var items = await this._repository.GetPaymentInfoAsync(DateTime.MinValue, DateTime.MaxValue, this.SafeOfficeId, this.PartnerId);
        return this.ApplySecurityFilter(items);
    }

    protected override Expression<Func<InvoicePaymentInfo, bool>> GetDateFilter(
    DateTime from,
    DateTime till)
  {
    throw new NotImplementedException();
  }

  protected override Task<int> CountListAsync(
    params Expression<Func<InvoicePaymentInfo, bool>>[] predicates)
  {
    throw new NotImplementedException();
  }

  protected override Task<IEnumerable<InvoicePaymentInfo>> GetListAsync(
    params Expression<Func<InvoicePaymentInfo, bool>>[] predicates)
  {
    throw new NotImplementedException();
  }

  public ICommand SelectOrViewDetailsCommand
  {
    get
    {
      return (ICommand) new MvxAsyncCommand(new Func<Task>(this.OnSelectOrViewDetailsAsync), (Func<bool>) (() => !this.IsBusy && this.SelectedItem != null));
    }
  }

  private Task OnSelectOrViewDetailsAsync()
  {
    return this.NavigationService.Navigate<DetailsViewModel<Invoice>, string>(this.SelectedItem.Id);
  }

  public override void Dispose()
  {
    base.Dispose();
    this._messageToken.Dispose();
  }
}
