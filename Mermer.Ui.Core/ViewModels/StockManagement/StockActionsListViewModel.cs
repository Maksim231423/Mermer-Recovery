// Decompiled with JetBrains decompiler
// Type: Mermer.Ui.Core.ViewModels.StockManagement.StockActionsListViewModel
// Assembly: Mermer.Ui.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: DC92D011-8413-44AC-9F10-F866D891CF66
// Assembly location: C:\Users\Admin\AppData\Local\Temp\Bofyhol\f9d7aa10a6\lib\net45\Mermer.Ui.Core.dll

using Mermer.Authorization.Services;
using Mermer.Commerce.Models;
using Mermer.Common.Settings;
using Mermer.CRM.Models;
using Mermer.Data.Storage;
using Mermer.Enterprise.Models;
using Mermer.FundsManagement.Models;
using Mermer.FundsManagement.Models.Extenders;
using Mermer.Mvvm.Messages;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using Mermer.Services;
using Mermer.StockManagement.Models;
using Mermer.StockManagement.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Common;
using Mermer.Ui.Core.ViewModels.Warehousing;
using Mermer.Warehousing.Models;
using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Platform;
using MvvmCross.Plugins.Messenger;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using System.Windows.Input;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.StockManagement;

public class StockActionsListViewModel : 
  ListViewModelBaseWithFilterDate<StockActionWithData>,
  IMvxViewModel<StockActionsFilter>,
  IMvxViewModel
{
  private readonly IConfigurator _configurator;
  private readonly IStockActionsRepository _repository;
  private readonly IRepository<Stock> _stocksRepository;
  private readonly MvxSubscriptionToken _messageToken;
    private List<object> _selectedWarehouseIds = new List<object>();
    private string _stockId;
  private string _selectedStockMessage;
  private StockActionsFilter _parameter;
  private bool _loaded;
    private string _currencyId;
    private readonly ILoginService _loginService;
    public Reference<Partner> Partners { get; }

    public virtual string CurrencyId
    {
        get => this._currencyId;
        set
        {
            if (this._currencyId == value) return;
            this._currencyId = value;
            this.RaisePropertyChanged(() => this.CurrencyId);

            // Мгновенный пересчет при смене валюты в комбобоксе
            this.ApplyCustomCurrencyRate();
        }
    }

    public Reference<Currency> Currencies { get; private set; }
    public StockActionsListViewModel(
    IMvxMessenger messenger,
    IConfigurator configurator,
    StockSearcher stockSearcher,
    Reference<Warehouse> warehouses,
    Reference<Partner> partners, // <-- ДОБАВИТЬ ЭТУ СТРОКУ
    Reference<Currency> currencies,
    IStockActionsRepository repository,
    IRepository<Stock> stocksRepository,
    IMvxNavigationService navigationService,
    IUserInteractionService userInteractionService)
    : base(messenger, navigationService, userInteractionService)
    {
        this._configurator = configurator;
        this._repository = repository;
        this._stocksRepository = stocksRepository;
        this._messageToken = messenger.Subscribe<DocumentModified<StockAction>>((Action<DocumentModified<StockAction>>)(async m => await this.Initialize()), MvxReference.Strong);
        this.Warehouses = warehouses;
        this.Partners = partners; // теперь переменная существует
        this.StockSearcher = stockSearcher;
        this.StockSearcher.ResultSelected += new SearchResultSelected(this.StockSearcher_ResultSelected);
        this.Types = new LocalizedTransactionTypes("Repricing");
        this.Currencies = currencies;

        try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }

        if (this.Currencies != null)
        {
            this.Currencies.Filter = c => !c.IsDisabled;
        }
    }

    private string _warehouseId;

    public string WarehouseId
    {
        get => this._warehouseId;
        set
        {
            if (this._warehouseId == value) return;
            this._warehouseId = value;
            this.RaisePropertyChanged(nameof(WarehouseId));

            if (!string.IsNullOrEmpty(value))
                this._selectedWarehouseIds = new List<object> { value };
            else
                this._selectedWarehouseIds = null;

            this.RaisePropertyChanged(nameof(SelectedWarehouseIds));
            this.RaisePropertyChanged(nameof(WarehouseIds));
            this.OnWarehouseFilterChanged();
        }
    }

    public string SelectedWarehouseId
    {
        get => this.WarehouseId;
        set => this.WarehouseId = value;
    }

    private object _selectedWarehouse;
    public object SelectedWarehouse
    {
        get => this._selectedWarehouse;
        set
        {
            this._selectedWarehouse = value;
            this.RaisePropertyChanged(nameof(SelectedWarehouse));

            var id = (value as Mermer.Enterprise.Models.Warehouse)?.Id
                  ?? (value as Mermer.Data.Models.IModel)?.Id
                  ?? value?.ToString();

            this.WarehouseId = id;
        }
    }


    public List<object> SelectedWarehouseIds
    {
        get => this._selectedWarehouseIds;
        set
        {
            if (this._selectedWarehouseIds != null && value != null && this._selectedWarehouseIds.SequenceEqual(value))
                return;

            this._selectedWarehouseIds = value;
            this._warehouseId = value?.FirstOrDefault()?.ToString();

            this.RaisePropertyChanged(nameof(SelectedWarehouseIds));
            this.RaisePropertyChanged(nameof(WarehouseId));
            this.RaisePropertyChanged(nameof(WarehouseIds));

            this.OnWarehouseFilterChanged();
        }
    }

    private void OnWarehouseFilterChanged()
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

    public string[] WarehouseIds
    {
        get
        {
            var list = this.SelectedWarehouseIds;
            if (list == null || !list.Any())
            {
                return this.Warehouses?.List?
                    .Select(w => w.Id)
                    .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                    .ToArray() ?? Array.Empty<string>();
            }

            var ids = new List<string>();

            foreach (var item in list)
            {
                if (item == null) continue;

                if (item is Mermer.Enterprise.Models.Warehouse wh)
                {
                    ids.Add(wh.Id);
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
                    return this.Warehouses?.List?
                        .Select(w => w.Id)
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

    public virtual string StockId
  {
    get => this._stockId;
    set
    {
      if (this.SetProperty<string>(ref this._stockId, value, nameof (StockId)) && !this.IsBusy)
        this.Initialize();
      this.RaisePropertyChanged<bool>((Expression<Func<bool>>) (() => this.StockIdSelected));
    }
  }

  public bool StockIdSelected => !string.IsNullOrEmpty(this.StockId);

  public virtual string SelectedStockMessage
  {
    get => this._selectedStockMessage;
    set
    {
      this.SetProperty<string>(ref this._selectedStockMessage, value, nameof (SelectedStockMessage));
    }
  }

  public StockSearcher StockSearcher { get; }

  public Reference<Warehouse> Warehouses { get; }

  public LocalizedTransactionTypes Types { get; }

  private void StockSearcher_ResultSelected(StockSearcher searcher, StockSearchResult result)
  {
    this.SelectedStockMessage = this["Showing actions for stock: {0} | {1}", new object[2]
    {
      (object) result.Code,
      (object) result.Name
    }];
    this.StockId = result.Id;
  }

  public void Prepare(StockActionsFilter parameter) => this._parameter = parameter;

    protected override async Task PreLoad()
    {
        if (this.Currencies != null)
        {
            this.Currencies.Filter = c => !c.IsDisabled;
        }

        if (this.Warehouses != null)
        {
            this.Warehouses.Filter = w => !w.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, w.Id);
        }

        if (this.Partners != null)
        {
            this.Partners.Filter = p => !p.IsDisabled;
        }

        // 1. Загружаем справочники
        await Task.WhenAll(
            this.Warehouses.Initialize(),
            this.Partners.Initialize(),
            this.StockSearcher.Initialize(),
            this.Currencies.Initialize()
        );

        // 2. Инициализируем базовые фильтры
        await base.PreLoad();

        if (!_loaded)
        {
            if (_parameter != null && _parameter.WarehouseIds != null && _parameter.WarehouseIds.Any())
            {
                _selectedWarehouseIds = _parameter.WarehouseIds
                    .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                    .Cast<object>()
                    .ToList();
                StockId = _parameter.StockId;
                DateFilterFrom = _parameter.DateFrom;
                DateFilterTill = _parameter.DateTill;

                if (!string.IsNullOrEmpty(StockId))
                {
                    Stock asyncStock = await _stocksRepository.GetAsync(StockId);
                    if (asyncStock != null)
                        SelectedStockMessage = this["Showing actions for stock: {0} | {1}", asyncStock.Code, asyncStock.Name];
                }
            }
            else
            {
                var appSettings = this._configurator.GetConfig<AppSettings>();
                string defaultWhId = appSettings?.DefaultWarehouseId;

                if (!string.IsNullOrEmpty(defaultWhId) &&
                    this.Warehouses?.List != null &&
                    this.Warehouses.List.Any(w => w.Id == defaultWhId && !w.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, w.Id)))
                {
                    this._warehouseId = defaultWhId;
                    this._selectedWarehouseIds = new List<object> { defaultWhId };
                }
                else
                {
                    this._selectedWarehouseIds = null;
                    this._warehouseId = null;
                }

                this._selectedWarehouse = null;
            }

            this.RaisePropertyChanged(nameof(SelectedWarehouseIds));
            this.RaisePropertyChanged(nameof(WarehouseId));
            this.RaisePropertyChanged(nameof(SelectedWarehouse));
            this.RaisePropertyChanged(nameof(WarehouseIds));
            _loaded = true;
        }

        if (string.IsNullOrEmpty(StockId))
            SelectedStockMessage = this["Showing actions for all stocks"];

        this.CurrencyId = null;
    }

    private void ApplyCustomCurrencyRate()
    {
        if (this.List == null) return;

        // 1. Обязательно ПРИСВАИВАЕМ пересчитанную коллекцию обратно в this.List,
        // чтобы PLinqInstantFeedbackDataSource увидел новую ссылку и перерисовал грид
        this.List = this.ApplyCustomCurrencyRate(this.List).ToList();
    }

    private IEnumerable<StockActionWithData> ApplyCustomCurrencyRate(IEnumerable<StockActionWithData> list)
    {
        if (list == null) return Enumerable.Empty<StockActionWithData>();

        // Если валюта не выбрана — сбрасываем в 0
        if (string.IsNullOrEmpty(this._currencyId))
        {
            var emptyCurList = list.ToList();
            foreach (var item in emptyCurList)
            {
                item.GrandTotalInCustomCurrency = 0m;
            }
            return emptyCurList;
        }

        // Поиск валюты без учета регистра GUID
        Currency currency = this.Currencies?.List?
            .FirstOrDefault(x => string.Equals(x.Id, this._currencyId, StringComparison.OrdinalIgnoreCase));

        // Если в справочнике Currencies курсы не подтянулись — пробуем достать из репозитория
        if (currency == null || currency.Rates == null || !currency.Rates.Any())
        {
            try
            {
                if (Mvx.CanResolve<IRepository<Currency>>())
                {
                    var repo = Mvx.Resolve<IRepository<Currency>>();
                    var freshList = repo.GetAsync().GetAwaiter().GetResult();
                    var freshCur = freshList?.FirstOrDefault(x => string.Equals(x.Id, this._currencyId, StringComparison.OrdinalIgnoreCase));
                    if (freshCur != null) currency = freshCur;
                }
            }
            catch { }
        }

        decimal rate = 1m;
        if (currency != null && !currency.IsDefault)
        {
            CurrencyRate rateInfo = null;
            try
            {
                rateInfo = currency.GetRate();
            }
            catch { }

            // Железный fallback: если GetRate() вернул null из-за несовпадения дат — берем последний курс
            if (rateInfo == null && currency.Rates != null && currency.Rates.Any())
            {
                rateInfo = currency.Rates.OrderByDescending(r => r.ValidFrom).FirstOrDefault();
            }

            if (rateInfo != null && rateInfo.Multiplier != 0m)
            {
                // GrandTotal (USD) -> GrandTotalInCustomCurrency (TMT)
                rate = rateInfo.Divider / rateInfo.Multiplier;
            }
        }

        var materialized = list.ToList();
        foreach (var item in materialized)
        {
            item.GrandTotalInCustomCurrency = Math.Round(item.GrandTotal * rate, 2, MidpointRounding.AwayFromZero);
        }

        return materialized;
    }

    private IEnumerable<StockActionWithData> ResolveRelatedObjectNames(IEnumerable<StockActionWithData> list)
    {
        if (list == null) return Enumerable.Empty<StockActionWithData>();

        var warehousesMap = this.Warehouses?.List?.ToDictionary(w => w.Id, w => w.Name, StringComparer.OrdinalIgnoreCase);
        var partnersMap = this.Partners?.List?.ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);

        var materialized = list.ToList();
        foreach (var item in materialized)
        {
            if (string.IsNullOrEmpty(item.ActionRelatedObjectName)) continue;

            // Если в ActionRelatedObjectName записан GUID склада (например, StockTransfer)
            if (warehousesMap != null && warehousesMap.TryGetValue(item.ActionRelatedObjectName, out var whName))
            {
                item.ActionRelatedObjectName = whName;
            }
            // Если в ActionRelatedObjectName записан GUID контрагента (покупка / продажа)
            else if (partnersMap != null && partnersMap.TryGetValue(item.ActionRelatedObjectName, out var partnerName))
            {
                item.ActionRelatedObjectName = partnerName;
            }
        }

        return materialized;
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

    protected override Task OnLoad()
  {
    if (this._parameter == null)
      return base.OnLoad();
    this._parameter = (StockActionsFilter) null;
    return this.LoadByDateAsync(false);
  }

    protected override async Task<int> CountFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var whIds = this.WarehouseIds;
        if (whIds.Length == 1 && whIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(new DateTime?(from), new DateTime?(till), this.StockId, whIds);
    }

    protected override async Task<int> CountFilteredListAsync(ListFilter filter)
    {
        var whIds = this.WarehouseIds;
        if (whIds.Length == 1 && whIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(new DateTime?(), new DateTime?(), this.StockId, whIds);
    }

    protected override async Task<IEnumerable<StockActionWithData>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var result = await this._repository.GetAsync(from, till, this.StockId, this.WarehouseIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionWarehouseId));
        result = ResolveRelatedObjectNames(result);
        return ApplyCustomCurrencyRate(result).ToList();
    }

    protected override async Task<IEnumerable<StockActionWithData>> GetFilteredListAsync(ListFilter filter)
    {
        var result = await this._repository.GetAsync(default(DateTime?), default(DateTime?), this.StockId, this.WarehouseIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionWarehouseId));
        result = ResolveRelatedObjectNames(result);
        return ApplyCustomCurrencyRate(result).ToList();
    }

    protected override Task<int> CountListAsync(params Expression<Func<StockActionWithData, bool>>[] predicates)
    {
        return Task.FromResult(0);
    }

    protected override async Task<IEnumerable<StockActionWithData>> GetListAsync(params Expression<Func<StockActionWithData, bool>>[] predicates)
    {
        var result = await this._repository.GetAsync(null, null, this.StockId, this.WarehouseIds);
        result = result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionWarehouseId));
        result = ResolveRelatedObjectNames(result);
        return ApplyCustomCurrencyRate(result).ToList();
    }

    protected override Expression<Func<StockActionWithData, bool>> GetDateFilter(DateTime from, DateTime till)
    {
        return x => true;
    }

    public ICommand RemoveSelectedStockId
  {
    get
    {
      return (ICommand) new MvxCommand(new Action(this.OnRemoveSelectedStockId), (Func<bool>) (() => !this.IsBusy));
    }
  }

  private void OnRemoveSelectedStockId() => this.StockId = (string) null;

  public ICommand SelectOrViewDetailsCommand
  {
    get
    {
      return (ICommand) new MvxAsyncCommand(new Func<Task>(this.OnSelectOrViewDetailsAsync), (Func<bool>) (() => !this.IsBusy && this.SelectedItem != null));
    }
  }

    private Task OnSelectOrViewDetailsAsync()
    {
        if (this.SelectedItem == null) return Task.CompletedTask;

        // Запоминаем ID товара, на который кликнул пользователь в реестре движений
        StockSlipDetailsViewModel.TargetStockIdToSelect = this.SelectedItem.ActionStockId;

        switch (this.SelectedItem.TransactionType)
        {
            case "Purchase":
            case "PurchaseReturn":
            case "Sales":
            case "SalesReturn":
                return this.NavigationService.Navigate<DetailsViewModel<Invoice>, string>(this.SelectedItem.TransactionId);
            case "RevisionDeficit":
            case "RevisionExceed":
            case "StockOpening":
            case "StockSpoilage":
            case "StockUsage":
                return this.NavigationService.Navigate<DetailsViewModel<StockSlip>, string>(this.SelectedItem.TransactionId);
            case "StockTransferDestination":
            case "StockTransferSource":
                return this.NavigationService.Navigate<DetailsViewModel<StockTransfer>, string>(this.SelectedItem.TransactionId);
            default:
                return Task.CompletedTask;
        }
    }

    public override void Dispose()
  {
    base.Dispose();
    this._messageToken?.Dispose();
  }
}
