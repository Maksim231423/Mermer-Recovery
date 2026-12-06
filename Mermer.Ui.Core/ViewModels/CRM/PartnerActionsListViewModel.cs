using Mermer.Commerce.Models;
using Mermer.Common.Settings;
using Mermer.CRM.Models;
using Mermer.CRM.Services;
using Mermer.Enterprise.Models;
using Mermer.FundsManagement.Models;
using Mermer.FundsManagement.Models.Extenders;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using Mermer.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Common;
using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Plugins.Messenger;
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

public class PartnerActionsListViewModel :
  ListViewModelBaseWithFilterDate<PartnerAction>,
  IMvxViewModel<PartnerActionsFilter>,
  IMvxViewModel
{
    private readonly IConfigurator _configurator;
    private readonly IPartnerActionsRepository _repository;
    private List<object> _selectedOfficeIds;
    private string _partnerId;
    private PartnerActionsFilter _parameter;
    private bool _loaded;
    private string _currencyId;
    private readonly ILoginService _loginService;

    public decimal ActionEffectInCustomCurrency { get; set; }

    public PartnerActionsListViewModel(
        IMvxMessenger messenger,
        IConfigurator configurator,
        Reference<Office> offices,
        Reference<Partner> partners,
        Reference<Currency> currencies,
        IPartnerActionsRepository repository,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService)
        : base(messenger, navigationService, userInteractionService)
    {
        this._configurator = configurator;
        this._repository = repository;
        this.Offices = offices;
        this.Partners = partners;
        this.Types = new LocalizedTransactionTypes("Repricing");
        this.Currencies = currencies;
        try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
        // ДОБАВИТЬ ЭТОТ БЛОК:
        // Сразу задаем дефолтный офис до старта любых асинхронных загрузок
        try
        {
            var appSettings = this._configurator.GetConfig<AppSettings>();
            if (!string.IsNullOrEmpty(appSettings?.DefaultOfficeId))
            {
                this._officeId = appSettings.DefaultOfficeId;
                this._selectedOfficeIds = new List<object> { appSettings.DefaultOfficeId };
            }
        }
        catch { }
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

    public Reference<Currency> Currencies { get; private set; }

    private string _officeId;

    public string OfficeId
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
                // Если ничего не выбрано — отдаем все доступные офисы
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
            if (!this.SetProperty<string>(ref this._partnerId, value, nameof(PartnerId)) || this.IsBusy)
                return;
            this.Initialize();
        }
    }

    public Reference<Office> Offices { get; }

    public Reference<Partner> Partners { get; }

    public LocalizedTransactionTypes Types { get; }

    public void Prepare(PartnerActionsFilter parameter) => this._parameter = parameter;

    protected override async Task PreLoad()
    {
        if (this.Partners != null)
        {
            this.Partners.Filter = x => !x.IsDisabled;
        }

        if (this.Offices != null)
        {
            this.Offices.Filter = o => !o.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, o.Id);
        }

        await Task.WhenAll(
            base.PreLoad(),
            Offices.Initialize(),
            Partners.Initialize(),
            Currencies.Initialize()
        );

        if (!_loaded)
        {
            if (_parameter != null)
            {
                SelectedOfficeIds = _parameter.OfficeIds?
                    .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                    .Cast<object>()
                    .ToList() ?? new List<object>();

                PartnerId = _parameter.PartnerId;
                DateFilterFrom = _parameter.DateFrom;
                DateFilterTill = _parameter.DateTill;
            }
            else
            {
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
                    var firstAllowed = this.Offices?.List?.FirstOrDefault(o => !o.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, o.Id));
                    if (firstAllowed != null)
                    {
                        this._officeId = firstAllowed.Id;
                        this._selectedOfficeIds = new List<object> { firstAllowed.Id };
                    }
                    else
                    {
                        this._selectedOfficeIds = null;
                        this._officeId = null;
                    }
                }

                this._selectedOffice = null;
                this.RaisePropertyChanged(nameof(SelectedOfficeIds));
                this.RaisePropertyChanged(nameof(OfficeId));
                this.RaisePropertyChanged(nameof(SelectedOffice));
                this.RaisePropertyChanged(nameof(OfficeIds));
            }

            _loaded = true;

            // ОБЯЗАТЕЛЬНО: Пересчитываем боковые фильтры-счетчики уже с точно примененным офисом!
            if (this.Filters != null && this.Filters.Any())
            {
                await Task.WhenAll(this.Filters.Select(f => f.Initialize()));
            }
        }

        CurrencyId = null;
    }

    protected override Task OnLoad()
    {
        if (this._parameter == null)
            return base.OnLoad();
        this._parameter = (PartnerActionsFilter)null;
        return this.LoadByDateAsync(false);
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

    protected override async Task<int> CountFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var offIds = this.OfficeIds;
        if (offIds.Length == 1 && offIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(new DateTime?(from), new DateTime?(till), this.PartnerId, offIds);
    }

    protected override async Task<int> CountFilteredListAsync(ListFilter filter)
    {
        var offIds = this.OfficeIds;
        if (offIds.Length == 1 && offIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(new DateTime?(), new DateTime?(), this.PartnerId, offIds);
    }

    protected override async Task<IEnumerable<PartnerAction>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var result = await this._repository.GetAsync(from, till, this.PartnerId, this.OfficeIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionOfficeId));
        return ApplyCustomCurrencyRate(result);
    }

    protected override async Task<IEnumerable<PartnerAction>> GetFilteredListAsync(ListFilter filter)
    {
        var result = await this._repository.GetAsync(default(DateTime?), default(DateTime?), this.PartnerId, this.OfficeIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionOfficeId));
        return ApplyCustomCurrencyRate(result);
    }

    protected override Expression<Func<PartnerAction, bool>> GetDateFilter(DateTime from, DateTime till)
    {
        return x => x.TransactionDate >= from && x.TransactionDate <= till;
    }

    protected override Task<int> CountListAsync(params Expression<Func<PartnerAction, bool>>[] predicates)
    {
        return this._repository.CountAsync(null, null, this.PartnerId, this.OfficeIds);
    }

    protected override async Task<IEnumerable<PartnerAction>> GetListAsync(params Expression<Func<PartnerAction, bool>>[] predicates)
    {
        var result = await this._repository.GetAsync(null, null, this.PartnerId, this.OfficeIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionOfficeId));
        return ApplyCustomCurrencyRate(result);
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
        switch (this.SelectedItem.TransactionType)
        {
            case "Collection":
            case "Payment":
                return this.NavigationService.Navigate<DetailsViewModel<Bill>, string>(this.SelectedItem.TransactionId);
            case "PartnerBalanceRevision":
            case "PartnerOpeningBalance":
                return this.NavigationService.Navigate<DetailsViewModel<PartnerSlip>, string>(this.SelectedItem.TransactionId);
            case "PartnerTransfer":
                return this.NavigationService.Navigate<DetailsViewModel<PartnerTransfer>, string>(this.SelectedItem.TransactionId);
            case "Purchase":
            case "PurchaseReturn":
            case "Sales":
            case "SalesReturn":
                return this.NavigationService.Navigate<DetailsViewModel<Invoice>, string>(this.SelectedItem.TransactionId);
            default:
                return Task.CompletedTask;
        }
    }

    private void ApplyCustomCurrencyRate() => this.List = this.ApplyCustomCurrencyRate(this.List);

    private IEnumerable<PartnerAction> ApplyCustomCurrencyRate(IEnumerable<PartnerAction> list)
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
            item.ActionEffectInCustomCurrency = item.ActionEffect * rate;
            return item;
        });
    }
}