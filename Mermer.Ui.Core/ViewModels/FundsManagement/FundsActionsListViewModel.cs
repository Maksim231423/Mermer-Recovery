using Mermer.Commerce.Models;
using Mermer.Common.Settings;
using Mermer.CRM.Models;
using Mermer.Enterprise.Models;
using Mermer.Finance.Models;
using Mermer.Finance.Spending.Models;
using Mermer.FundsManagement.Models;
using Mermer.FundsManagement.Models.Extenders;
using Mermer.FundsManagement.Services;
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
namespace Mermer.Ui.Core.ViewModels.FundsManagement;

public class FundsActionsListViewModel :
    ListViewModelBaseWithFilterDate<FundsAction>,
    IMvxViewModel<FundsActionsFilter>,
    IMvxViewModel
{
    private readonly IConfigurator _configurator;
    private readonly IFundsActionsRepository _repository;
    private List<object> _selectedDepositoryIds;
    private FundsActionsFilter _parameter;
    private bool _loaded;
    private string _currencyId;
    private readonly ILoginService _loginService;

    public virtual string CurrencyId
    {
        get => this._currencyId;
        set
        {
            if (!this.SetProperty<string>(ref this._currencyId, value, nameof(CurrencyId)) || this.IsBusy)
                return;

            // Мгновенный пересчет колонки в памяти без выгрузки данных
            this.ApplyCustomCurrencyRate();
        }
    }

    public Reference<Currency> Currencies { get; private set; }

    public FundsActionsListViewModel(
        IMvxMessenger messenger,
        IConfigurator configurator,
        Reference<Partner> partners,
        Reference<Depository> depositories,
        Reference<Currency> currencies,
        IFundsActionsRepository repository,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService)
        : base(messenger, navigationService, userInteractionService)
    {
        this._configurator = configurator;
        this._repository = repository;
        this.Partners = partners;
        this.Depositories = depositories;
        this.Types = new LocalizedTransactionTypes("Repricing");
        this.Currencies = currencies;
       
        try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
        // Исключаем удаленные валюты из списка
        this.Currencies.Filter = c => !c.IsDisabled;

        // Устанавливаем дефолтную кассу сразу до старта любых жизненных циклов
        try
        {
            var appSettings = this._configurator.GetConfig<AppSettings>();
            string defaultDepId = appSettings?.DefaultDepositoryId;
            if (!string.IsNullOrEmpty(defaultDepId))
            {
                this._depositoryId = defaultDepId;
                this._selectedDepositoryIds = new List<object> { defaultDepId };
            }
        }
        catch { }
    }

    private string _depositoryId;

    public string DepositoryId
    {
        get => this._depositoryId;
        set
        {
            if (this._depositoryId == value) return;
            this._depositoryId = value;
            this.RaisePropertyChanged(nameof(DepositoryId));

            if (!string.IsNullOrEmpty(value))
            {
                this._selectedDepositoryIds = new List<object> { value };
            }
            else
            {
                this._selectedDepositoryIds = null;
            }

            this.RaisePropertyChanged(nameof(SelectedDepositoryIds));
            this.RaisePropertyChanged(nameof(DepositoryIds));
            this.OnDepositoryFilterChanged();
        }
    }

    public string SelectedDepositoryId
    {
        get => this.DepositoryId;
        set => this.DepositoryId = value;
    }

    private object _selectedDepository;
    public object SelectedDepository
    {
        get => this._selectedDepository;
        set
        {
            this._selectedDepository = value;
            this.RaisePropertyChanged(nameof(SelectedDepository));

            var id = (value as Mermer.Enterprise.Models.Depository)?.Id
                  ?? (value as Mermer.Data.Models.IModel)?.Id
                  ?? value?.ToString();

            this.DepositoryId = id;
        }
    }

    public List<object> SelectedDepositoryIds
    {
        get => this._selectedDepositoryIds;
        set
        {
            if (this._selectedDepositoryIds != null && value != null && this._selectedDepositoryIds.SequenceEqual(value))
                return;

            this._selectedDepositoryIds = value;
            this._depositoryId = value?.FirstOrDefault()?.ToString();

            this.RaisePropertyChanged(nameof(SelectedDepositoryIds));
            this.RaisePropertyChanged(nameof(DepositoryId));
            this.RaisePropertyChanged(nameof(DepositoryIds));

            this.OnDepositoryFilterChanged();
        }
    }

    private void OnDepositoryFilterChanged()
    {
        if (!this._loaded || this.IsBusy) return;

        // Запуск строго в UI-диспетчере
        this.InvokeOnMainThread(async () =>
        {
            if (this.SelectedFilter != null)
            {
                await this.LoadByFilterAsync(this.SelectedFilter, false);
            }
            else
            {
                await this.LoadByDateAsync(false);
            }

            if (this.Filters != null)
            {
                await Task.WhenAll(this.Filters.Select(f => f.Initialize()));
            }
        });
    }

    public string[] DepositoryIds
    {
        get
        {
            var list = this.SelectedDepositoryIds;
            if (list == null || !list.Any())
            {
                // Если ничего не выбрано — отдаем все кассы, разрешенные пользователю
                return this.Depositories?.List?
                    .Select(d => d.Id)
                    .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                    .ToArray() ?? Array.Empty<string>();
            }

            var ids = new List<string>();

            foreach (var item in list)
            {
                if (item == null) continue;

                // 1. Если UI передал сам объект модели кассы
                if (item is Mermer.Enterprise.Models.Depository dep)
                {
                    ids.Add(dep.Id);
                    continue;
                }

                // 2. Если UI передал объект с интерфейсом IModel
                if (item is Mermer.Data.Models.IModel model)
                {
                    ids.Add(model.Id);
                    continue;
                }

                // 3. Если передан маркер "Select All"
                string str = item.ToString();
                if (string.Equals(str, "All", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "Select All", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "SelectAll", StringComparison.OrdinalIgnoreCase))
                {
                    return this.Depositories?.List?
                        .Select(d => d.Id)
                        .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                        .ToArray() ?? Array.Empty<string>();
                }

                // 4. Если передан обычный ID (строка через запятую или GUID)
                var split = str.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var s in split)
                {
                    var cleanId = s.Trim();
                    if (!string.IsNullOrEmpty(cleanId) && cleanId != "00000000-0000-0000-0000-000000000000")
                    {
                        ids.Add(cleanId);
                    }
                }
            }

            var result = ids
                .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            // Если список был задан, но все ID оказались отфильтрованы — возвращаем заведомо невалидный ID,
            // чтобы репозиторий не вернул все записи подряд
            return result.Length > 0 ? result : new[] { "__NO_ACCESS__" };
        }
    }

    public Reference<Partner> Partners { get; }
    public Reference<Depository> Depositories { get; }
    public LocalizedTransactionTypes Types { get; }

    public void Prepare(FundsActionsFilter parameter) => this._parameter = parameter;

    public override Task<bool> OnCloseAsync()
    {
        return this.NavigationService.Close(this).ContinueWith(_ => true);
    }

    protected override async Task PreLoad()
    {
        this.Depositories.Filter = d => !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id);
        this.Currencies.Filter = c => !c.IsDisabled;

        await Task.WhenAll(
            base.PreLoad(),
            Depositories.Initialize(),
            Partners.Initialize(),
            Currencies.Initialize()
        );

        if (!this._loaded)
        {
            if (this._parameter != null)
            {
                this.SelectedDepositoryIds = this._parameter.DepositoryIds?
                    .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                    .Cast<object>()
                    .ToList() ?? new List<object>();

                this.DateFilterFrom = this._parameter.DateFrom;
                this.DateFilterTill = this._parameter.DateTill;
            }
            else
            {
                var appSettings = this._configurator.GetConfig<AppSettings>();
                string defaultDepId = appSettings?.DefaultDepositoryId;

                if (!string.IsNullOrEmpty(defaultDepId) &&
                    this.Depositories?.List != null &&
                    this.Depositories.List.Any(d => d.Id == defaultDepId && !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id)))
                {
                    this._depositoryId = defaultDepId;
                    this._selectedDepositoryIds = new List<object> { defaultDepId };
                }
                else
                {
                    var firstAllowed = this.Depositories?.List?.FirstOrDefault(d => !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id));
                    if (firstAllowed != null)
                    {
                        this._depositoryId = firstAllowed.Id;
                        this._selectedDepositoryIds = new List<object> { firstAllowed.Id };
                    }
                    else
                    {
                        this._selectedDepositoryIds = null;
                        this._depositoryId = null;
                    }
                }

                this._selectedDepository = null;
                this.RaisePropertyChanged(nameof(SelectedDepositoryIds));
                this.RaisePropertyChanged(nameof(DepositoryId));
                this.RaisePropertyChanged(nameof(SelectedDepository));
                this.RaisePropertyChanged(nameof(DepositoryIds));
            }

            this._loaded = true;

            // Пересчитываем боковые плитки-счетчики уже с точно примененной кассой
            if (this.Filters != null && this.Filters.Any())
            {
                await Task.WhenAll(this.Filters.Select(f => f.Initialize()));
            }
        }

        this._currencyId = null;
        this.RaisePropertyChanged(nameof(CurrencyId));
    }

    private void ApplyCustomCurrencyRate()
    {
        if (this.List == null) return;
        this.List = this.ApplyCustomCurrencyRate(this.List).ToList();
        this.RaisePropertyChanged(nameof(List));
    }

    private IEnumerable<FundsAction> ApplyCustomCurrencyRate(IEnumerable<FundsAction> list)
    {
        if (list == null) return Enumerable.Empty<FundsAction>();

        decimal rate = 0m;
        if (!string.IsNullOrEmpty(this._currencyId))
        {
            var currency = this.Currencies?.List?.SingleOrDefault(x => x.Id == this._currencyId);
            var rateObj = currency != null ? currency.GetRate() : null;

            if (rateObj != null && rateObj.Multiplier != 0m)
                rate = rateObj.Divider / rateObj.Multiplier;
        }

        foreach (var item in list)
        {
            item.ActionEffectInCustomCurrency = Math.Round(item.ActionEffect * rate, 2, MidpointRounding.AwayFromZero);
        }

        return list;
    }

    protected override Task OnLoad()
    {
        if (this._parameter == null)
            return base.OnLoad();

        this._parameter = null;
        return this.LoadByDateAsync(false);
    }

    // Подсчет всегда идет по датам и кассам, currencyId передается null
    protected override async Task<int> CountFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var depIds = this.DepositoryIds;
        if (depIds.Length == 1 && depIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(from, till, null, depIds);
    }

    protected override async Task<int> CountFilteredListAsync(ListFilter filter)
    {
        var depIds = this.DepositoryIds;
        if (depIds.Length == 1 && depIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(null, null, null, depIds);
    }

    protected override async Task<IEnumerable<FundsAction>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var result = await this._repository.GetAsync(from, till, null, this.DepositoryIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionDepositoryId));
        return ApplyCustomCurrencyRate(result).ToList();
    }

    protected override async Task<IEnumerable<FundsAction>> GetFilteredListAsync(ListFilter filter)
    {
        var result = await this._repository.GetAsync(null, null, null, this.DepositoryIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionDepositoryId));
        return ApplyCustomCurrencyRate(result).ToList();
    }

    protected override Task<int> CountListAsync(params Expression<Func<FundsAction, bool>>[] predicates) => throw new NotImplementedException();
    protected override Task<IEnumerable<FundsAction>> GetListAsync(params Expression<Func<FundsAction, bool>>[] predicates) => throw new NotImplementedException();
    protected override Expression<Func<FundsAction, bool>> GetDateFilter(DateTime from, DateTime till) => throw new NotImplementedException();

    public ICommand SelectOrViewDetailsCommand
    {
        get
        {
            return new MvxAsyncCommand(this.OnSelectOrViewDetailsAsync, () => !this.IsBusy && this.SelectedItem != null);
        }
    }

    private Task OnSelectOrViewDetailsAsync()
    {
        switch (this.SelectedItem.TransactionType)
        {
            case "Collection":
            case "Payment":
                return this.NavigationService.Navigate<DetailsViewModel<Bill>, string>(this.SelectedItem.TransactionId);
            case "ExpenseSlip":
                return this.NavigationService.Navigate<DetailsViewModel<ExpenseSlip>, string>(this.SelectedItem.TransactionId);
            case "FundsOpening":
            case "FundsRevisionDeficit":
            case "FundsRevisionExceed":
                return this.NavigationService.Navigate<DetailsViewModel<FundsSlip>, string>(this.SelectedItem.TransactionId);
            case "FundsTransferDestination":
            case "FundsTransferSource":
                return this.NavigationService.Navigate<DetailsViewModel<FundsTransfer>, string>(this.SelectedItem.TransactionId);
            case "Purchase":
            case "PurchaseReturn":
            case "Sales":
            case "SalesReturn":
                return this.NavigationService.Navigate<DetailsViewModel<Invoice>, string>(this.SelectedItem.TransactionId);
            default:
                return Task.CompletedTask;
        }
    }
}