using Mermer.Authorization.Services;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Enterprise.Models;
using Mermer.FundsManagement.Models;
using Mermer.Mvvm.Services;
using Mermer.Services;
using Mermer.StockManagement.Models;
using Mermer.StockManagement.Models.Extenders;
using Mermer.StockManagement.Services;
using Mermer.Transactions.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.Services;
using Mermer.Ui.Core.ViewModels.Common;
using Mermer.Ui.Core.ViewModels.Transactions;
using Mermer.Warehousing.Models;
using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Mermer.Authorization.Enums;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Warehousing;

public class StockSlipDetailsViewModel :
  StockTransactionDetailsViewModel<StockSlip, StockSlipLine, StockSlipType>,
  IMvxViewModel<StockSlipType>,
  IMvxViewModel
{
    private StockSlipType _newSlipType = StockSlipType.StockUsage;
    private readonly IPrintingService _printingService;
    public static string TargetStockIdToSelect { get; set; }
    public event Action RefreshSummaryRequested;

    public StockSlipDetailsViewModel(
      CopyCreate copyCreate,
      IConfigurator configurator,
      ILoginService loginService,
      StockSearcher stockSearcher,
      Reference<Currency> currencies,
      Reference<Warehouse> warehouses,
      IPrintingService printingService,
      IRepository<StockSlip> repository,
      IListAuthorizer<StockSlip> authorizer,
      IStocksRepository stocksRepository,
      IMvxNavigationService navigationService,
      ITransactionCodeGenerationService codegentor,
      IUserInteractionService userInteractionService)
      : base(copyCreate, repository, authorizer, configurator, loginService, stockSearcher, currencies, warehouses, stocksRepository, navigationService, codegentor, userInteractionService)
    {
        this._printingService = printingService;
    }

    public void Prepare(StockSlipType parameter) => this._newSlipType = parameter;

    protected override async Task PreLoad()
    {
        await base.PreLoad();

        if (this.Types == null || !this.Types.Any())
        {
            this.Types = Enum.GetValues(typeof(StockSlipType))
                .Cast<StockSlipType>()
                .Select(x => new ListHelper<StockSlipType>
                {
                    Text = x.ToString(), // Безопасное имя без вызова падающего индексатора локализации
                    Value = x
                }).ToArray();

            if (string.IsNullOrEmpty(this.ItemId))
            {
                this.CanChangeType = true;
            }
        }

        // Инициализируем только если они действительно еще не загружены
        if (Currencies != null && (Currencies.List == null || !Currencies.List.Any()))
            await Currencies.Initialize();

        if (Warehouses != null && (Warehouses.List == null || !Warehouses.List.Any()))
            await Warehouses.Initialize();
    }

    protected override async Task PostLoad()
    {
        await base.PostLoad();

        if (Details == null) return;

        // Фильтрация складов по правам пользователя
        if (Warehouses != null && Warehouses.List != null)
        {
            try
            {
                Warehouses.Filter = w => !w.IsDisabled && AccountSecurityHelper.CanRead(LoginService, w.Id);
                Warehouses.RaisePropertyChanged("List");
            }
            catch { }
        }

        // Определяем базовую валюту документа без циклов по строкам
        var lineCurrencyId = Details.Lines?.FirstOrDefault(l => !string.IsNullOrEmpty(l.CurrencyId))?.CurrencyId;

        if (!string.IsNullOrEmpty(lineCurrencyId))
        {
            Details.DisplayCurrencyId = lineCurrencyId;
        }
        else if (Currencies?.List != null)
        {
            var active = Currencies.List.Where(c => !c.IsDisabled).ToList();
            string defCurFromSettings = AppSettings?.DefaultCurrencyId;

            if (!string.IsNullOrEmpty(defCurFromSettings) && active.Any(c => c.Id == defCurFromSettings))
            {
                Details.DisplayCurrencyId = defCurFromSettings;
            }
            else
            {
                Details.DisplayCurrencyId = active.FirstOrDefault(c => c.IsDefault)?.Id ?? active.FirstOrDefault()?.Id;
            }
        }

        if (string.IsNullOrEmpty(ItemId))
        {
            Details.SlipType = _newSlipType;

            if (string.IsNullOrEmpty(Details.WarehouseId) || !AccountSecurityHelper.CanOperate(LoginService, Details.WarehouseId))
            {
                var firstAllowed = Warehouses?.List?.Where(Warehouses.Filter).FirstOrDefault();
                Details.WarehouseId = firstAllowed?.Id;
            }
        }

        if (StockSearcher != null && !string.IsNullOrEmpty(Details.DisplayCurrencyId))
        {
            var prop = StockSearcher.GetType().GetProperty("CurrencyId");
            prop?.SetValue(StockSearcher, Details.DisplayCurrencyId);
        }

        SubscribeLines();

        // АВТОВЫДЕЛЕНИЕ ПОЗИЦИИ: выполняем в фоне после полной загрузки окна
        if (!string.IsNullOrEmpty(TargetStockIdToSelect) && Details.Lines != null)
        {
            var stockIdToFind = TargetStockIdToSelect;
            TargetStockIdToSelect = null;

            _ = Task.Run(() =>
            {
                var targetLine = Details.Lines.FirstOrDefault(l =>
                    string.Equals(l.StockId, stockIdToFind, StringComparison.OrdinalIgnoreCase));

                if (targetLine != null)
                {
                    InvokeOnMainThread(() =>
                    {
                        SelectedLine = targetLine;
                    });
                }
            });
        }
    }

    protected override void Details_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        base.Details_PropertyChanged(sender, e);

        if (e.PropertyName == "Lines")
        {
            SubscribeLines();
        }

        // При установке валюты НЕ пересчитываем все 2000 строк во время загрузки (IsBusy)
        if (e.PropertyName == "DisplayCurrencyId" && !this.IsBusy)
        {
            var newCurrencyId = this.Details?.DisplayCurrencyId;

            if (StockSearcher != null && !string.IsNullOrEmpty(newCurrencyId))
            {
                var prop = StockSearcher.GetType().GetProperty("CurrencyId");
                prop?.SetValue(StockSearcher, newCurrencyId);
            }

            if (this.Details?.Lines != null)
            {
                foreach (var line in this.Details.Lines)
                {
                    if (string.IsNullOrEmpty(ItemId) && (line.Price == 0m || string.IsNullOrEmpty(line.CurrencyId)))
                    {
                        line.CurrencyId = newCurrencyId;
                        line.RaisePropertyChanged("CurrencyId");
                    }
                    line.RaisePropertyChanged("DisplayTotal");
                }
            }

            this.Details?.RaisePropertyChanged("DisplayTotal");
            RefreshSummaryRequested?.Invoke();
        }

        if (e.PropertyName != "IsPriceEditable" || this.Details == null || this.Details.IsPriceEditable)
            return;

        // Пересчет цен только если пользователь вручную снял галочку IsPriceEditable
        if (this.Details.Lines != null && !this.IsBusy)
        {
            foreach (StockSlipLine line in (System.Collections.ObjectModel.Collection<StockSlipLine>)this.Details.Lines)
            {
                Stock fromStocksCache = this.GetFromStocksCache(line.StockId);
                if (fromStocksCache == null) continue;

                Decimal num = line.Quantity > 0 ? (line.ActionQuantity / line.Quantity) : 1m;
                DateTime? date = new DateTime?(this.Details.Date);
                StockPrice price = fromStocksCache.GetPrice(date);
                if (price != null)
                {
                    line.Price = price.Price * num;
                    line.CurrencyId = price.CurrencyId;
                }
            }
        }
    }

    private void SubscribeLines()
    {
        if (Details?.Lines != null)
        {
            Details.Lines.CollectionChanged -= Lines_CollectionChanged;
            Details.Lines.CollectionChanged += Lines_CollectionChanged;

            foreach (var line in Details.Lines)
            {
                line.PropertyChanged -= Line_PropertyChanged;
                line.PropertyChanged += Line_PropertyChanged;

                if (string.IsNullOrEmpty(ItemId) && !string.IsNullOrEmpty(Details.DisplayCurrencyId))
                {
                    if (string.IsNullOrEmpty(line.CurrencyId) || line.Price == 0m)
                    {
                        line.CurrencyId = Details.DisplayCurrencyId;
                        line.RaisePropertyChanged("CurrencyId");
                    }
                }
            }
        }
    }

    public override Task<bool> OnCloseAsync()
    {
        CleanupSubscriptions();
        return base.OnCloseAsync();
    }

    private void Lines_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
        {
            foreach (var item in e.NewItems)
            {
                if (item is StockSlipLine line)
                {
                    if (!string.IsNullOrEmpty(Details?.DisplayCurrencyId))
                    {
                        line.CurrencyId = Details.DisplayCurrencyId;
                        line.RaisePropertyChanged("CurrencyId");
                    }

                    line.PropertyChanged -= Line_PropertyChanged;
                    line.PropertyChanged += Line_PropertyChanged;
                }
            }
            RefreshSummaryRequested?.Invoke();
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null)
        {
            foreach (var item in e.OldItems)
            {
                if (item is StockSlipLine line)
                    line.PropertyChanged -= Line_PropertyChanged;
            }
            RefreshSummaryRequested?.Invoke();
        }
        else if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            RefreshSummaryRequested?.Invoke();
        }
    }

    private void Line_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "Price" or "Quantity" or "DisplayTotal" or "Total" or "CurrencyId")
        {
            RefreshSummaryRequested?.Invoke();
        }
    }

    protected override async Task<bool> OnSaveAsync()
    {
        try
        {
            if (string.IsNullOrEmpty(Details.WarehouseId))
            {
                throw new Exception(this["Field '{0}' is required", this["Warehouse"]]);
            }

            // Защита: проверка прав на проведение складских операций
            if (!AccountSecurityHelper.CanOperate(LoginService, Details.WarehouseId))
            {
                throw new Exception("You do not have permission to operate with the selected warehouse.");
            }

            if (Details.Lines == null || !Details.Lines.Any())
            {
                throw new Exception(this["Document cannot be empty"]);
            }

            foreach (var line in Details.Lines)
            {
                if (line.Quantity <= 0)
                    throw new Exception(this["Quantity must be greater than zero"]);

                if (Details.IsPriceEditable && line.Price < 0)
                    throw new Exception(this["Price cannot be negative"]);

                if (string.IsNullOrEmpty(line.CurrencyId))
                    throw new Exception(this["Field '{0}' is required", this["Currency"]]);
            }

            // КАЛЬКУЛЯТОР ПРОСМОТРА:
            // Перед сохранением сбрасываем валюту шапки обратно в базовую валюту документа (валюту строк или TMT из настроек),
            // чтобы временный пересчет в USD не сохранялся в базу данных
            var baseDocCurrencyId = Details.Lines?.FirstOrDefault(l => !string.IsNullOrEmpty(l.CurrencyId))?.CurrencyId
                                    ?? AppSettings?.DefaultCurrencyId;

            if (!string.IsNullOrEmpty(baseDocCurrencyId) && Details.DisplayCurrencyId != baseDocCurrencyId)
            {
                Details.DisplayCurrencyId = baseDocCurrencyId;
                Details.UpdateCurrencyConvertion();
            }
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
            return false;
        }

        _newSlipType = Details.SlipType;
        if (!await base.OnSaveAsync())
            return false;

        await _printingService.PrintStockSlip(Details);
        return true;
    }

    

    protected override async Task OnSelectedLineEditAsync()
    {
        StockSlipDetailsViewModel detailsViewModel = this;
        Stock stocksCacheAsync = await detailsViewModel.GetFromStocksCacheAsync(detailsViewModel.SelectedLine.StockId);
        IMvxNavigationService navigationService = detailsViewModel.NavigationService;
        StockSlipDetailsLineEditViewModel.Params @params = new StockSlipDetailsLineEditViewModel.Params();
        @params.StockCode = stocksCacheAsync.Code;
        @params.StockName = stocksCacheAsync.Name;
        @params.Quantity = detailsViewModel.SelectedLine.Quantity;
        @params.UnitId = detailsViewModel.SelectedLine.UnitId;
        @params.Units = (IEnumerable<StockUnit>)stocksCacheAsync.Units;
        @params.Price = detailsViewModel.SelectedLine.Price;
        @params.CurrencyId = !string.IsNullOrEmpty(detailsViewModel.SelectedLine.CurrencyId)
            ? detailsViewModel.SelectedLine.CurrencyId
            : detailsViewModel.Details.DisplayCurrencyId;
        @params.Currencies = detailsViewModel.Currencies.List;
        @params.IsPriceEditable = detailsViewModel.Details.IsPriceEditable;
        CancellationToken cancellationToken = new CancellationToken();
        StockTransactionDetailsLineEditViewModel.Result result = await navigationService.Navigate<StockSlipDetailsLineEditViewModel, StockSlipDetailsLineEditViewModel.Params, StockTransactionDetailsLineEditViewModel.Result>(@params, cancellationToken: cancellationToken);
        if (result == null)
            return;
        detailsViewModel.SelectedLine.Quantity = result.Quantity;
        detailsViewModel.SelectedLine.UnitId = result.UnitId;
        if (!detailsViewModel.Details.IsPriceEditable)
            return;
        detailsViewModel.SelectedLine.Price = result.Price;
        detailsViewModel.SelectedLine.CurrencyId = result.CurrencyId;
    }

    public ICommand PrintCommand
    {
        get
        {
            return (ICommand)new MvxAsyncCommand(new Func<Task>(this.OnPrintCommandAsync), (Func<bool>)(() => !this.IsBusy && !this.IsDirty));
        }
    }

    protected virtual async Task OnPrintCommandAsync()
    {
        StockSlipDetailsViewModel detailsViewModel = this;
        await detailsViewModel._printingService.PrintStockSlip(detailsViewModel.Details, true);
    }
    protected override void CleanupSubscriptions()
    {
        if (Details?.Lines != null)
        {
            Details.Lines.CollectionChanged -= Lines_CollectionChanged;
            foreach (var line in Details.Lines)
            {
                line.PropertyChanged -= Line_PropertyChanged;
            }
        }

        base.CleanupSubscriptions();
    }
}