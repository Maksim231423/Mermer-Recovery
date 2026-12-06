using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Plugins.Messenger;
using Mermer.Common.Settings;
using Mermer.CRM.Models;
using Mermer.CRM.Services;
using Mermer.Enterprise.Models;
using Mermer.FundsManagement.Models;
using Mermer.FundsManagement.Models.Extenders;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Common;
using Mermer.Mvvm.Services;
using Mermer.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using System.Windows.Input;
using Mermer.Authorization.Services;
using MvvmCross.Platform;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.CRM;

public class PartnerBalancesListViewModel :
  ListViewModelBaseWithFilterDate<PartnerBalanceByTypeWithBalance>
{
    private readonly IConfigurator _configurator;
    private readonly IPartnerBalancesRepository _repository;
    private System.Collections.Generic.List<object> _selectedOfficeIds;
    private string _partnerId;
    private string _currencyId;
    private bool _loaded;
    private readonly ILoginService _loginService;


    public PartnerBalancesListViewModel(
      IMvxMessenger messenger,
      IConfigurator configurator,
      Reference<Office> offices,
      Reference<Partner> partners,
      Reference<Currency> currencies,
      IPartnerBalancesRepository repository,
      IMvxNavigationService navigationService,
      IUserInteractionService userInteractionService)
      : base(messenger, navigationService, userInteractionService)
    {
        this._configurator = configurator;
        this._repository = repository;
        this.Offices = offices;
        this.Partners = partners;
        this.Currencies = currencies;
        try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
    }


    private string _officeId;

    public virtual string OfficeId
    {
        get => this._officeId;
        set
        {
            if (this._officeId == value) return;
            this._officeId = value;
            this.RaisePropertyChanged(nameof(OfficeId));

            if (!string.IsNullOrEmpty(value))
                this._selectedOfficeIds = new List<object> { value };
            else
                this._selectedOfficeIds = null;

            this.RaisePropertyChanged(nameof(SelectedOfficeIds));
            this.RaisePropertyChanged(nameof(OfficeIds));
            this.OnOfficeFilterChanged();
        }
    }

    public string SelectedOfficeId
    {
        get => this.OfficeId;
        set => this.OfficeId = value;
    }

    private object _selectedOffice;
    public object SelectedOffice
    {
        get => this._selectedOffice;
        set
        {
            this._selectedOffice = value;
            this.RaisePropertyChanged(nameof(SelectedOffice));

            var id = (value as Mermer.Enterprise.Models.Office)?.Id
                  ?? (value as Mermer.Data.Models.IModel)?.Id
                  ?? value?.ToString();

            this.OfficeId = id;
        }
    }

    public List<object> SelectedOfficeIds
    {
        get => this._selectedOfficeIds;
        set
        {
            if (this._selectedOfficeIds != null && value != null && this._selectedOfficeIds.SequenceEqual(value))
                return;

            this._selectedOfficeIds = value;
            this._officeId = value?.FirstOrDefault()?.ToString();

            this.RaisePropertyChanged(nameof(SelectedOfficeIds));
            this.RaisePropertyChanged(nameof(OfficeId));
            this.RaisePropertyChanged(nameof(OfficeIds));

            this.OnOfficeFilterChanged();
        }
    }

    private void OnOfficeFilterChanged()
    {
        if (!this._loaded || this.IsBusy) return;

        this.InvokeOnMainThread(async () =>
        {
            if (this.SelectedFilter != null)
                await this.LoadByFilterAsync(this.SelectedFilter, false);
            else
                await this.LoadByDateAsync(false);

            if (this.Filters != null)
                await Task.WhenAll(this.Filters.Select(f => f.Initialize()));
        });
    }

    public string[] OfficeIds
    {
        get
        {
            var list = this.SelectedOfficeIds;
            if (list == null || !list.Any())
            {
                return this.Offices?.List?
                    .Select(o => o.Id)
                    .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                    .ToArray() ?? Array.Empty<string>();
            }

            var ids = new List<string>();

            foreach (var item in list)
            {
                if (item == null) continue;

                if (item is Mermer.Enterprise.Models.Office off)
                {
                    ids.Add(off.Id);
                    continue;
                }

                if (item is Mermer.Data.Models.IModel model)
                {
                    ids.Add(model.Id);
                    continue;
                }

                string str = item.ToString();
                if (string.Equals(str, "All", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "Select All", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "SelectAll", StringComparison.OrdinalIgnoreCase))
                {
                    return this.Offices?.List?
                        .Select(o => o.Id)
                        .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                        .ToArray() ?? Array.Empty<string>();
                }

                var split = str.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var s in split)
                {
                    var cleanId = s.Trim();
                    if (!string.IsNullOrEmpty(cleanId) && cleanId != "00000000-0000-0000-0000-000000000000")
                        ids.Add(cleanId);
                }
            }

            var result = ids
                .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return result.Length > 0 ? result : new[] { "__NO_ACCESS__" };
        }
    }


    public virtual string PartnerId
    {
        get => this._partnerId;
        set
        {
            if (!this.SetProperty<string>(ref this._partnerId, value, nameof(PartnerId)))
                return;

            this.OnOfficeFilterChanged();
        }
    }

    public virtual string CurrencyId
    {
        get => this._currencyId;
        set
        {
            if (!this.SetProperty<string>(ref this._currencyId, value, nameof(CurrencyId)) || this.IsBusy)
                return;
            this.ApplyCustomCurrencyRate();
        }
    }

    public Reference<Office> Offices { get; }

    public Reference<Partner> Partners { get; }

    public Reference<Currency> Currencies { get; }

    protected override async Task PreLoad()
    {
        if (this.Partners != null)
        {
            this.Partners.Filter = x => !x.IsDisabled;
        }

        if (this.Offices != null)
        {
            this.Offices.Filter = x => !x.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, x.Id);
        }

        if (this.Currencies != null)
        {
            this.Currencies.Filter = x => !x.IsDisabled;
        }

        await Task.WhenAll(
            base.PreLoad(),
            Offices.Initialize(),
            Partners.Initialize(),
            Currencies.Initialize()
        );

        if (!this._loaded)
        {
            // Считываем филиал/офис по умолчанию из настроек (AUTOPARTS)
            var appSettings = this._configurator.GetConfig<AppSettings>();
            string defaultOfficeId = appSettings?.DefaultOfficeId;

            if (!string.IsNullOrEmpty(defaultOfficeId) &&
                this.Offices?.List != null &&
                this.Offices.List.Any(o => o.Id == defaultOfficeId && !o.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, o.Id)))
            {
                this._officeId = defaultOfficeId;
                this._selectedOfficeIds = new List<object> { defaultOfficeId };
            }
            else
            {
                this._selectedOfficeIds = null;
                this._officeId = null;
            }

            this._selectedOffice = null;
            this.RaisePropertyChanged(nameof(SelectedOfficeIds));
            this.RaisePropertyChanged(nameof(OfficeId));
            this.RaisePropertyChanged(nameof(SelectedOffice));
            this.RaisePropertyChanged(nameof(OfficeIds));
            this._loaded = true;
        }

        CurrencyId = null;
    }

    protected virtual async Task LoadByFilterAsync(ListFilter filter, bool setBusy = true)
    {
        if (setBusy) this.IsBusy = true;
        try
        {
            if (filter is ListFilterByDate listFilterByDate)
            {
                this.DateFilterFrom = listFilterByDate.From;
                this.DateFilterTill = listFilterByDate.Till;
                this.List = await this.GetFilteredListByDateAsync(this.DateFilterFrom, this.DateFilterTillInclusive);
            }
            else
            {
                this.List = await this.GetFilteredListAsync(filter);
            }

            this.SubCaption = filter.Title;
        }
        catch (Exception ex)
        {
            this.UserInteractionService?.ShowExceptionMessage(ex);
        }
        finally
        {
            if (setBusy) this.IsBusy = false;
        }
    }

    protected override async Task<IEnumerable<PartnerBalanceByTypeWithBalance>> GetFilteredListByDateAsync(
    DateTime from,
    DateTime till)
    {
        var result = await this._repository.GetByTypeAsync(from, till, this.PartnerId, this.OfficeIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.OfficeId));
        return this.ApplyCustomCurrencyRate(result);
    }

    protected override async Task<IEnumerable<PartnerBalanceByTypeWithBalance>> GetFilteredListAsync(
       ListFilter filter)
    {
        var result = await this._repository.GetByTypeAsync(DateTime.MinValue, DateTime.MaxValue, this.PartnerId, this.OfficeIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.OfficeId));
        return this.ApplyCustomCurrencyRate(result);
    }

    private void ApplyCustomCurrencyRate() => this.List = this.ApplyCustomCurrencyRate(this.List);

    private IEnumerable<PartnerBalanceByTypeWithBalance> ApplyCustomCurrencyRate(
        IEnumerable<PartnerBalanceByTypeWithBalance> list)
    {
        if (list == null) return list;

        decimal rate = 0M;

        if (!string.IsNullOrEmpty(this._currencyId))
        {
            Currency currency = this.Currencies?.List?.SingleOrDefault(x => x.Id == this._currencyId);
            CurrencyRate rate1 = currency?.GetRate();

            if (rate1 != null && rate1.Multiplier != 0M)
            {
                rate = rate1.Divider / rate1.Multiplier;
            }
        }

        return list.Select(item =>
        {
            item.ResultingBalanceInCustomCurrency = item.ResultingBalance * rate;
            return item;
        });
    }

    public ICommand SelectOrViewDetailsCommand
    {
        get
        {
            return (ICommand)new MvxAsyncCommand(new Func<Task>(this.OnSelectOrViewDetailsAsync), (Func<bool>)(() => !this.IsBusy && this.SelectedItem != null));
        }
    }

    private Task OnSelectOrViewDetailsAsync()
    {
        return this.NavigationService.Navigate<PartnerActionsListViewModel, PartnerActionsFilter>(new PartnerActionsFilter()
        {
            OfficeIds = new string[1]
          {
        this.SelectedItem.OfficeId
          },
            PartnerId = this.SelectedItem.PartnerId,
            DateFrom = this.DateFilterFrom,
            DateTill = this.DateFilterTill
        });
    }

    public ICommand ShowActionsCommand
    {
        get
        {
            return (ICommand)new MvxAsyncCommand(new Func<Task>(this.OnShowActionsAsync), (Func<bool>)(() => !this.IsBusy));
        }
    }

    private Task OnShowActionsAsync()
    {
        return this.NavigationService.Navigate<PartnerActionsListViewModel, PartnerActionsFilter>(new PartnerActionsFilter()
        {
            OfficeIds = this.OfficeIds,
            PartnerId = this.PartnerId,
            DateFrom = this.DateFilterFrom,
            DateTill = this.DateFilterTill
        });
    }

    protected override Expression<Func<PartnerBalanceByTypeWithBalance, bool>> GetDateFilter(DateTime from, DateTime till)
    {
        return x => true;
    }

    protected override async Task<IEnumerable<PartnerBalanceByTypeWithBalance>> GetListAsync(
      params Expression<Func<PartnerBalanceByTypeWithBalance, bool>>[] predicates)
    {
        return await this.GetFilteredListByDateAsync(this.DateFilterFrom, this.DateFilterTillInclusive);
    }

    protected override async Task<int> CountListAsync(
      params Expression<Func<PartnerBalanceByTypeWithBalance, bool>>[] predicates)
    {
        var items = await this.GetListAsync(predicates);
        return items?.Count() ?? 0;
    }

    protected override async Task<int> CountFilteredListAsync(ListFilter filter)
    {
        var items = await this.GetFilteredListAsync(filter);
        return items?.Count() ?? 0;
    }

    protected override async Task<int> CountFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var items = await this.GetFilteredListByDateAsync(from, till);
        return items?.Count() ?? 0;
    }
}