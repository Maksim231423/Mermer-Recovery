using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Plugins.Messenger;
using Mermer.Common.Settings;
using Mermer.Enterprise.Models;
using Mermer.StockManagement.Models;
using Mermer.StockManagement.Services;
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
namespace Mermer.Ui.Core.ViewModels.StockManagement;

public class StockBalancesListViewModel :
    ListViewModelBaseWithFilterDate<StockBalanceByTypeWithBalanceAndData>
{
    private readonly IConfigurator _configurator;
    private readonly IStockBalancesRepository _repository;
    private List<object> _selectedWarehouseIds;
    private bool _aggregateWarehouses = true;
    private string _stockId;
    private string _selectedStockMessage;
    private bool _initialized;
    private readonly ILoginService _loginService;

    public StockBalancesListViewModel(
        IMvxMessenger messenger,
        IConfigurator configurator,
        StockSearcher stockSearcher,
        Reference<Warehouse> warehouses,
        IStockBalancesRepository repository,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService)
        : base(messenger, navigationService, userInteractionService)
    {
        this._repository = repository;
        this._configurator = configurator;
        this.Warehouses = warehouses;
        this.StockSearcher = stockSearcher;
        this.StockSearcher.ResultSelected += this.StockSearcher_ResultSelected;
        try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
    }

    public StockSearcher StockSearcher { get; }

    public Reference<Warehouse> Warehouses { get; }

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
        if (!this._initialized || this.IsBusy) return;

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

    public virtual bool AggregateWarehouses
    {
        get => this._aggregateWarehouses;
        set
        {
            if (!this.SetProperty(ref this._aggregateWarehouses, value, nameof(AggregateWarehouses)))
                return;

            this.OnWarehouseFilterChanged();
        }
    }

    public virtual string StockId
    {
        get => this._stockId;
        set
        {
            if (!this.SetProperty(ref this._stockId, value, nameof(StockId)))
                return;

            this.RaisePropertyChanged(() => this.StockIdSelected);
            this.OnWarehouseFilterChanged();
        }
    }

    public bool StockIdSelected => !string.IsNullOrEmpty(this.StockId);

    public virtual string SelectedStockMessage
    {
        get => this._selectedStockMessage;
        set => this.SetProperty(ref this._selectedStockMessage, value, nameof(SelectedStockMessage));
    }

    private void StockSearcher_ResultSelected(StockSearcher searcher, StockSearchResult result)
    {
        this.SelectedStockMessage = this["Showing balances for stock: {0} | {1}", new object[2]
        {
            result.Code,
            result.Name
        }];
        this.StockId = result.Id;
    }

    protected override async Task PreLoad()
    {
        if (this.Warehouses != null)
        {
            this.Warehouses.Filter = w => !w.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, w.Id);
        }

        // 1. Загружаем справочники
        await Task.WhenAll(
            this.Warehouses.Initialize(),
            this.StockSearcher.Initialize()
        );

        // 2. Инициализируем фильтры базового класса
        await base.PreLoad();

        if (!this._initialized)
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
            this.RaisePropertyChanged(nameof(SelectedWarehouseIds));
            this.RaisePropertyChanged(nameof(WarehouseId));
            this.RaisePropertyChanged(nameof(SelectedWarehouse));
            this.RaisePropertyChanged(nameof(WarehouseIds));
            this._initialized = true;
        }

        if (string.IsNullOrEmpty(this.StockId))
            this.SelectedStockMessage = this["Showing balances for all stocks"];
    }

    private void UpdateFilters()
    {
        try
        {
            // Уведомляем UI об изменении фильтров для пересчета значений счетчиков
            this.RaisePropertyChanged(() => this.Filters);
        }
        catch { }
    }

    // ── ЗАГРУЗКА ДАННЫХ В ТАБЛИЦУ ──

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

    // Плитка "All Records"
    protected override async Task<IEnumerable<StockBalanceByTypeWithBalanceAndData>> GetFilteredListAsync(ListFilter filter)
    {
        var whIds = this.WarehouseIds;
        if (whIds.Length == 1 && whIds[0] == "__NO_ACCESS__")
            return Enumerable.Empty<StockBalanceByTypeWithBalanceAndData>();

        var result = await this._repository.GetByTypeAsync(whIds, this.StockId, DateTime.MinValue, DateTime.MaxValue, this.AggregateWarehouses);
        return result?.Where(x => string.IsNullOrEmpty(x.WarehouseId) || AccountSecurityHelper.CanRead(this._loginService, x.WarehouseId));
    }

    // Фильтры по периодам дат
    protected override async Task<IEnumerable<StockBalanceByTypeWithBalanceAndData>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var whIds = this.WarehouseIds;
        if (whIds.Length == 1 && whIds[0] == "__NO_ACCESS__")
            return Enumerable.Empty<StockBalanceByTypeWithBalanceAndData>();

        var result = await this._repository.GetByTypeAsync(whIds, this.StockId, from, till, this.AggregateWarehouses);
        return result?.Where(x => string.IsNullOrEmpty(x.WarehouseId) || AccountSecurityHelper.CanRead(this._loginService, x.WarehouseId));
    }

    protected override async Task<IEnumerable<StockBalanceByTypeWithBalanceAndData>> GetListAsync(
        params Expression<Func<StockBalanceByTypeWithBalanceAndData, bool>>[] predicates)
    {
        var result = await this._repository.GetByTypeAsync(this.WarehouseIds, this.StockId, DateTime.MinValue, DateTime.MaxValue, this.AggregateWarehouses);
        return result?.Where(x => string.IsNullOrEmpty(x.WarehouseId) || AccountSecurityHelper.CanRead(this._loginService, x.WarehouseId));
    }

    // ── ПОДСЧЁТ СЧЁТЧИКОВ НА ПЛИТКАХ ──

    // Счётчик плитки "All Records"
    protected override async Task<int> CountFilteredListAsync(ListFilter filter)
    {
        var items = await this.GetFilteredListAsync(filter);
        return items?.Count() ?? 0;
    }

    // Счётчик для плиток дат (#Today, #This Week, #This Year и т.д.)
    protected override async Task<int> CountFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var items = await this.GetFilteredListByDateAsync(from, till);
        return items?.Count() ?? 0;
    }

    protected override Task<int> CountListAsync(params Expression<Func<StockBalanceByTypeWithBalanceAndData, bool>>[] predicates)
    {
        return Task.FromResult(0);
    }

    protected override Expression<Func<StockBalanceByTypeWithBalanceAndData, bool>> GetDateFilter(DateTime from, DateTime till)
    {
        return x => true;
    }

    // ── КОМАНДЫ ──

    public ICommand RemoveSelectedStockId => new MvxCommand(this.OnRemoveSelectedStockId, () => !this.IsBusy);

    private void OnRemoveSelectedStockId() => this.StockId = null;

    public ICommand SelectOrViewDetailsCommand =>
        new MvxAsyncCommand(this.OnSelectOrViewDetailsAsync, () => !this.IsBusy && this.SelectedItem != null);

    private Task OnSelectOrViewDetailsAsync()
    {
        string[] strArray;
        if (this.AggregateWarehouses || string.IsNullOrEmpty(this.SelectedItem.WarehouseId))
            strArray = this.WarehouseIds;
        else
            strArray = new[] { this.SelectedItem.WarehouseId };

        var filter = new StockActionsFilter
        {
            WarehouseIds = strArray,
            StockId = this.SelectedItem.StockId,
            DateFrom = this.DateFilterFrom,
            DateTill = this.DateFilterTill
        };

        return this.NavigationService.Navigate<StockActionsListViewModel, StockActionsFilter>(filter);
    }

    public ICommand ShowActionsCommand =>
        new MvxAsyncCommand(this.OnShowActionsAsync, () => !this.IsBusy);

    private Task OnShowActionsAsync()
    {
        var filter = new StockActionsFilter
        {
            WarehouseIds = this.WarehouseIds,
            StockId = this.StockId,
            DateFrom = this.DateFilterFrom,
            DateTill = this.DateFilterTill
        };

        return this.NavigationService.Navigate<StockActionsListViewModel, StockActionsFilter>(filter);
    }
}