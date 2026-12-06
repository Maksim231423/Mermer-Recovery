using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using Mermer.Authorization.Services;
using Mermer.Commerce.Models;
using Mermer.CRM.Models;
using Mermer.CRM.Services;
using Mermer.Enterprise.Models;
using Mermer.FundsManagement.Models;
using Mermer.StockManagement.Models;
using Mermer.StockManagement.Services;
using Mermer.Transactions.Models;
using Mermer.Transactions.Models.Authorizers;
using Mermer.Transactions.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.Services;
using Mermer.Ui.Core.ViewModels.Common;
using Mermer.Ui.Core.ViewModels.StockManagement;
using Mermer.Ui.Core.ViewModels.Transactions;
using Mermer.Ui.Core.ViewModels.Warehousing.Ordering;
using Mermer.Data;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using Mermer.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Mermer.Authorization.Enums;

namespace Mermer.Ui.Core.ViewModels.Commerce;

public class InvoiceDetailsViewModel :
    StockTransactionDetailsViewModel<Invoice, InvoiceLine, InvoiceType>,
    IMvxViewModel<InvoiceType>,
    IMvxViewModel
{
    private readonly IPrintingService _printingService;
    private readonly IStocksRepository _stocksRepository;
    private readonly IPartnerBalancesRepository _partnerBalancesRepository;
    private InvoiceType _newInvoiceType = InvoiceType.Sales;
    private PartnerBalanceResult _partnerBalanceToDate;
    private string[] _priceGroupNames;
    private bool _isInitializing;

    public InvoiceDetailsViewModel(
        CopyCreate copyCreate,
        IRepository<Invoice> repository,
        ITransactionAuthorizer<Invoice> authorizer,
        IConfigurator configurator,
        ILoginService loginService,
        StockSearcher stockSearcher,
        Reference<Office> offices,
        Reference<Partner> partners,
        Reference<Currency> currencies,
        Reference<Warehouse> warehouses,
        IPrintingService printingService,
        Reference<Depository> depositories,
        IStocksRepository stocksRepository,
        IMvxNavigationService navigationService,
        ITransactionCodeGenerationService codegentor,
        IUserInteractionService userInteractionService,
        IPartnerBalancesRepository partnerBalancesRepository)
        : base(copyCreate, repository, authorizer, configurator, loginService, stockSearcher, currencies, warehouses, stocksRepository, navigationService, codegentor, userInteractionService)
    {
        _printingService = printingService;
        _stocksRepository = stocksRepository;
        _partnerBalancesRepository = partnerBalancesRepository;
        Offices = offices;
        Partners = partners;
        Depositories = depositories;

        DiscountTypes = Enum.GetValues(typeof(InvoiceDiscountType)).Cast<InvoiceDiscountType>().Select(x => new ListHelper<InvoiceDiscountType>
        {
            Text = this[x.ToString()],
            Value = x
        }).ToArray();
    }

    public Reference<Office> Offices { get; }
    public Reference<Partner> Partners { get; }
    public Reference<Depository> Depositories { get; }
    public ListHelper<InvoiceDiscountType>[] DiscountTypes { get; set; }

    /// <summary>
    /// 3-й блок баланса отображается только тогда, когда выбран партнер И есть долг / неполная оплата (эффект на баланс не нулевой)
    /// </summary>
    public bool CanShowPartnerBalance
    {
        get
        {
            if (Details == null || string.IsNullOrEmpty(Details.PartnerId))
                return false;

            // 1. Если кассир нажал (или сохранил) галочку "Effect Balance" — показываем всегда
            if (Details.DebitCreditLeftAmount)
                return true;

            // 2. Если есть неоплаченный остаток к доплате
            if (Details.DocumentLeftTotal > 0)
                return true;

            // 3. Если есть ненулевой эффект (в валюте чека Document...)
            return Details.DocumentDebitTotal != 0m || Details.DocumentCreditTotal != 0m;
        }
    }

    public override Invoice Details
    {
        get => base.Details;
        set
        {
            base.Details = value;
            if (!_isInitializing)
            {
                UpdatePartnerBalance();
            }
        }
    }

    public virtual PartnerBalanceResult PartnerBalanceToDate
    {
        get => _partnerBalanceToDate;
        set
        {
            SetProperty(ref _partnerBalanceToDate, value);
            RaisePropertyChanged(() => PartnerBalanceResult);
        }
    }

    public virtual PartnerBalanceResult PartnerBalanceResult
    {
        get
        {
            if (PartnerBalanceToDate == null) return null;
            return new PartnerBalanceResult
            {
                Balance = PartnerBalanceToDate.Balance + (Details?.DisplayDebitCreditTotal ?? 0m)
            };
        }
    }

    public virtual string[] PriceGroupNames
    {
        get => _priceGroupNames;
        set => SetProperty(ref _priceGroupNames, value);
    }

    //// <summary>
    /// Алиас для XAML и проверок (базовая логика вычисляется в TransactionDetailsViewModel через ITransactionAuthorizer)
    /// </summary>

    public void Prepare(InvoiceType parameter) => _newInvoiceType = parameter;

    protected override Task LoadFacetsAsync()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var facets = await _stocksRepository.GetFacets("PriceGroupNames");
                if (facets != null && facets.ContainsKey("PriceGroupNames"))
                {
                    InvokeOnMainThread(() => PriceGroupNames = facets["PriceGroupNames"].Select(x => x.Key).ToArray());
                }
            }
            catch { }
        });

        return Task.CompletedTask;
    }

    protected override Task PreLoad()
    {
        return Task.WhenAll(
            base.PreLoad(),
            Offices.Initialize(),
            Partners.Initialize(),
            Depositories.Initialize(),
            Warehouses.Initialize(),
            Currencies.Initialize()
        );
    }

    protected override async Task OnLoad()
    {
        _isInitializing = true;
        try
        {
            await base.OnLoad();
            if (!string.IsNullOrEmpty(ItemId)) return;

            Details.InvoiceType = _newInvoiceType;

            // Подставляем только филиал, склад и кассу с правом Operate
            string defOffice = AppSettings.DefaultOfficeId;
            Details.OfficeId = AccountSecurityHelper.CanOperate(LoginService, defOffice)
                ? defOffice
                : Offices?.List?.FirstOrDefault(o => !o.IsDisabled && AccountSecurityHelper.CanOperate(LoginService, o.Id))?.Id;

            string defWh = AppSettings.DefaultWarehouseId;
            Details.WarehouseId = AccountSecurityHelper.CanOperate(LoginService, defWh)
                ? defWh
                : Warehouses?.List?.FirstOrDefault(w => !w.IsDisabled && AccountSecurityHelper.CanOperate(LoginService, w.Id))?.Id;

            string defDep = AppSettings.DefaultDepositoryId;
            Details.DepositoryId = AccountSecurityHelper.CanOperate(LoginService, defDep)
                ? defDep
                : Depositories?.List?.FirstOrDefault(d => !d.IsDisabled && AccountSecurityHelper.CanOperate(LoginService, d.Id))?.Id;

            Details.StockPriceGroup = AppSettings.DefaultStockPriceGroup;
            Details.DueDate = DateTime.Now.AddDays(AppSettings.DefaultDueDateInDays).Date;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    protected override async Task PostLoad()
    {
        _isInitializing = true;
        try
        {
            await base.PostLoad();

            // 1. Быстрая инициализация коллекций без лишних пересозданий
            Details.Payments ??= new WatchedObservableCollection<InvoicePayment>();
            Details.Changes ??= new WatchedObservableCollection<InvoicePayment>();
            Details.Discounts ??= new WatchedObservableCollection<InvoiceDiscount>();
            Details.CurrencyConvertions ??= new WatchedObservableCollection<CurrencyConvertion>();

            // 2. Параллельный прогрев кэша товаров для строк без UnitId
            if (Details?.Lines != null && Details.Lines.Any())
            {
                var linesWithoutUnit = Details.Lines
                    .Where(l => string.IsNullOrEmpty(l.UnitId) && !string.IsNullOrEmpty(l.StockId))
                    .ToList();

                if (linesWithoutUnit.Any())
                {
                    var distinctStockIds = linesWithoutUnit.Select(l => l.StockId).Distinct().ToList();
                    await Task.WhenAll(distinctStockIds.Select(id => GetFromStocksCacheAsync(id)));

                    foreach (var line in linesWithoutUnit)
                    {
                        var stock = await GetFromStocksCacheAsync(line.StockId);
                        line.UnitId = stock?.UnitId
                                   ?? stock?.Units?.FirstOrDefault(u => u.IsDefault)?.Id
                                   ?? stock?.Units?.FirstOrDefault()?.Id;
                    }
                }

                foreach (var line in Details.Lines)
                {
                    line.UpdateStockUnitConvertion();
                    line.UpdateCurrencyConvertion();
                }
            }

            // 3. Актуализация валютных конвертаций документа
            var activeCurrencies = Currencies?.List?.Where(c => !c.IsDisabled).ToList();
            if (activeCurrencies != null && activeCurrencies.Any())
            {
                var activeIds = activeCurrencies.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                // УДАЛЯЕМ удаленные/отключенные валюты из накладной:
                if (Details.CurrencyConvertions != null)
                {
                    for (int i = Details.CurrencyConvertions.Count - 1; i >= 0; i--)
                    {
                        var conv = Details.CurrencyConvertions[i];
                        if (string.IsNullOrEmpty(conv.CurrencyId) || !activeIds.Contains(conv.CurrencyId))
                        {
                            Details.CurrencyConvertions.RemoveAt(i);
                        }
                    }
                }

                var docDate = Details.Date != default ? Details.Date.Date : DateTime.Today;

                foreach (var currency in activeCurrencies)
                {
                    CurrencyRate matchedRate = null;
                    if (currency.Rates != null && currency.Rates.Any())
                    {
                        matchedRate = currency.Rates
                            .Where(r => r.ValidFrom.Date <= docDate)
                            .OrderByDescending(r => r.ValidFrom)
                            .FirstOrDefault()
                            ?? currency.Rates.OrderByDescending(r => r.ValidFrom).FirstOrDefault();
                    }

                    decimal mult = (matchedRate != null && matchedRate.Multiplier != 0m) ? matchedRate.Multiplier : 1m;
                    decimal div = (matchedRate != null && matchedRate.Divider != 0m) ? matchedRate.Divider : 1m;

                    var existingConv = Details.CurrencyConvertions.FirstOrDefault(c => string.Equals(c.CurrencyId, currency.Id, StringComparison.OrdinalIgnoreCase));
                    if (existingConv != null)
                    {
                        existingConv.Multiplier = mult;
                        existingConv.Divider = div;
                    }
                    else
                    {
                        Details.CurrencyConvertions.Add(new CurrencyConvertion
                        {
                            CurrencyId = currency.Id,
                            Multiplier = mult,
                            Divider = div
                        });
                    }
                }

                Details.UpdateCurrencyConvertion();
            }

            // 4. Актуализация конвертации строк оплаты
            if (Details.Payments != null)
            {
                foreach (var p in Details.Payments)
                {
                    p.UpdateCurrencyConvertion();
                    p.UpdateDisplayCurrencyId(false);
                }
            }

            if (Details.Changes != null)
            {
                foreach (var c in Details.Changes)
                {
                    c.UpdateCurrencyConvertion();
                    c.UpdateDisplayCurrencyId(false);
                }
            }

            // 5. Пакетное обновление связанных свойств интерфейса
            RaisePropertyChanged(() => Details);
            RaisePropertyChanged(() => PartnerBalanceToDate);
            RaisePropertyChanged(() => PartnerBalanceResult);
            RaisePropertyChanged(() => CanShowPartnerBalance);
            RaisePropertyChanged(() => CanCreateAggregatedStockOrder);
            RaisePropertyChanged(() => CanShowNewPrices);
            RaisePropertyChanged(() => CanChangeDate);

            StockSearcher.PriceGroup = Details.StockPriceGroup;
            StockSearcher.ShowLastPurchasePrice = AppSettings.ShowLastPurchasePriceOnSearch;
            StockSearcher.WarehouseId = Details.WarehouseId;

            Partners.Filter = x => !x.IsDisabled || x.Id == Details?.PartnerId;
            Offices.Filter = x => !x.IsDisabled && (AccountSecurityHelper.CanOperate(LoginService, x.Id) || (!string.IsNullOrEmpty(ItemId) && x.Id == Details?.OfficeId && AccountSecurityHelper.CanRead(LoginService, x.Id)));

            UpdateFacilityFilters();

            if (string.IsNullOrEmpty(ItemId) && (Details.Lines == null || Details.Lines.Count == 0))
            {
                this.IsDirty = false;
            }
        }
        finally
        {
            _isInitializing = false;
        }

        // 6. Запуск расчета сальдо строго один раз после полной готовности формы
        UpdatePartnerBalance();
    }

    protected override void Details_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        base.Details_PropertyChanged(sender, e);
        if (_isInitializing) return;

        if (e.PropertyName == "DisplayCurrencyId")
        {
            StockSearcher.CurrencyId = Details.DisplayCurrencyId;

            if (!string.IsNullOrEmpty(StockSearcher.SearchText))
            {
                var temp = StockSearcher.SearchText;
                StockSearcher.SearchText = "";
                StockSearcher.SearchText = temp;
            }
        }

        if (e.PropertyName == "WarehouseId")
        {
            StockSearcher.WarehouseId = Details.WarehouseId;
            UpdatePartnerBalance();
        }

        if (e.PropertyName == "Date" || e.PropertyName == "PartnerId" || e.PropertyName == "WarehouseId" || e.PropertyName == "DisplayCurrencyId")
            UpdatePartnerBalance();
        else if (e.PropertyName == "DisplayDebitCreditTotal")
            RaisePropertyChanged(() => PartnerBalanceResult);
        else if (e.PropertyName == "InvoiceType")
        {
            RaisePropertyChanged(() => CanSelectSource);
            RaisePropertyChanged(() => CanCreateAggregatedStockOrder);
            RaisePropertyChanged(() => CanShowNewPrices);
        }
        else if (e.PropertyName == "OfficeId")
            UpdateFacilityFilters();
        else if (e.PropertyName == "StockPriceGroup")
            StockSearcher.PriceGroup = Details.StockPriceGroup;

        RaisePropertyChanged(() => CanSelectSource);
        RaisePropertyChanged(() => CanShowPartnerBalance);
    }

    private void UpdateFacilityFilters()
    {
        Warehouses.Filter = x =>
        {
            if (x.IsDisabled && !string.Equals(x.Id, Details?.WarehouseId, StringComparison.OrdinalIgnoreCase))
                return false;

            bool hasAccess = AccountSecurityHelper.CanOperate(LoginService, x.Id) ||
                             (!string.IsNullOrEmpty(ItemId) && string.Equals(x.Id, Details?.WarehouseId, StringComparison.OrdinalIgnoreCase) && AccountSecurityHelper.CanRead(LoginService, x.Id));

            if (!hasAccess)
                return false;

            if (string.IsNullOrWhiteSpace(Details?.OfficeId))
                return true;

            if (string.IsNullOrWhiteSpace(x.OfficeId))
                return true;

            return string.Equals(x.OfficeId, Details.OfficeId, StringComparison.OrdinalIgnoreCase);
        };

        Depositories.Filter = x =>
        {
            if (x.IsDisabled && !string.Equals(x.Id, Details?.DepositoryId, StringComparison.OrdinalIgnoreCase))
                return false;

            bool hasAccess = AccountSecurityHelper.CanOperate(LoginService, x.Id) ||
                             (!string.IsNullOrEmpty(ItemId) && string.Equals(x.Id, Details?.DepositoryId, StringComparison.OrdinalIgnoreCase) && AccountSecurityHelper.CanRead(LoginService, x.Id));

            if (!hasAccess)
                return false;

            if (string.IsNullOrWhiteSpace(Details?.OfficeId))
                return true;

            if (string.IsNullOrWhiteSpace(x.OfficeId))
                return true;

            return string.Equals(x.OfficeId, Details.OfficeId, StringComparison.OrdinalIgnoreCase);
        };

        Warehouses?.RaisePropertyChanged("List");
        Depositories?.RaisePropertyChanged("List");
        Offices?.RaisePropertyChanged("List");
    }

    private void UpdatePartnerBalance()
    {
        if (Details == null || string.IsNullOrEmpty(Details.PartnerId) || string.IsNullOrEmpty(Details.OfficeId))
        {
            PartnerBalanceToDate = null;
            return;
        }

        var officeId = Details.OfficeId;
        var partnerId = Details.PartnerId;
        var date = Details.Date;
        var docId = Details.Id;
        var displayCurrencyId = Details.DisplayCurrencyId;

        Task.Run(async () =>
        {
            try
            {
                var balanceResult = _partnerBalancesRepository != null
                    ? await _partnerBalancesRepository.GetBalanceToDateAsync(officeId, partnerId, date, docId)
                    : null;

                decimal rawBalance = balanceResult?.Balance ?? 0m;
                decimal multiplier = 1m;
                decimal divider = 1m;

                if (!string.IsNullOrEmpty(displayCurrencyId) && Details?.CurrencyConvertions != null)
                {
                    var conv = Details.CurrencyConvertions.FirstOrDefault(x => x.CurrencyId == displayCurrencyId);
                    if (conv != null)
                    {
                        multiplier = conv.Multiplier != 0 ? conv.Multiplier : 1m;
                        divider = conv.Divider != 0 ? conv.Divider : 1m;
                    }
                }

                var finalBalance = rawBalance / multiplier * divider;

                InvokeOnMainThread(() =>
                {
                    PartnerBalanceToDate = new PartnerBalanceResult { Balance = finalBalance };
                });
            }
            catch
            {
                InvokeOnMainThread(() =>
                {
                    PartnerBalanceToDate = new PartnerBalanceResult { Balance = 0m };
                });
            }
        });
    }

    protected override async Task<bool> OnSaveAsync()
    {
        try
        {
            // 0. Возврат валюты из калькулятора в базовую валюту накладной
            var baseDocCurrencyId = Details.DocumentCurrencyId;
            if (!string.IsNullOrEmpty(baseDocCurrencyId) && Details.DisplayCurrencyId != baseDocCurrencyId)
            {
                Details.DisplayCurrencyId = baseDocCurrencyId;
                Details.UpdateCurrencyConvertion();
            }

            // 1. Проверка обязательных полей и прав Operate
            if (string.IsNullOrWhiteSpace(Details.OfficeId) || Details.OfficeId == Guid.Empty.ToString())
                throw new Exception("Office is not selected! Please select an office.");

            if (!AccountSecurityHelper.CanOperate(LoginService, Details.OfficeId))
                throw new Exception("Access Denied: You do not have permission to operate with the selected office.");

            if (string.IsNullOrWhiteSpace(Details.WarehouseId) || Details.WarehouseId == Guid.Empty.ToString())
                throw new Exception("Warehouse is not selected! Please select a warehouse.");

            if (!AccountSecurityHelper.CanOperate(LoginService, Details.WarehouseId))
                throw new Exception("Access Denied: You do not have permission to operate with the selected warehouse.");

            if (string.IsNullOrWhiteSpace(Details.DepositoryId) || Details.DepositoryId == Guid.Empty.ToString())
                throw new Exception("Depository/Account is not selected! Please select a depository.");

            if (!AccountSecurityHelper.CanOperate(LoginService, Details.DepositoryId))
                throw new Exception("Access Denied: You do not have permission to operate with the selected depository.");

            // 2. Валидация оплаты и продажи в долг (строго по доменной модели)
            if (Details.IsPayed)
            {
                // Чек оплачен полностью: продажа за наличные/карту закрыта.
                // Если клиент не был выбран, очищаем поля долга, чтобы исключить артефакты в БД.
                if (string.IsNullOrWhiteSpace(Details.PartnerId) || Details.PartnerId == Guid.Empty.ToString())
                {
                    Details.PartnerId = null;
                    Details.DebitCreditLeftAmount = false;
                }
            }
            else
            {
                // Чек оплачен НЕ полностью:
                // А. Если кассир не нажал флаг "Записать остаток в долг", продажу завершать нельзя
                if (!Details.DebitCreditLeftAmount)
                {
                    throw new Exception("Payment has not been fully received! Please enter the payment amount or check the 'Debit/Credit Left Amount' box.");
                }

                // Б. Если остаток идёт в долг, контрагент обязателен
                if (string.IsNullOrWhiteSpace(Details.PartnerId) || Details.PartnerId == Guid.Empty.ToString())
                {
                    throw new Exception("Cannot sell on credit without a selected customer!");
                }
            }

            // 3. Проверка кредитного лимита партнёра (если оформлен долг)
            if (!string.IsNullOrEmpty(Details.PartnerId) && Details.IsDebitCredit)
            {
                Partner partner = Partners.List?.SingleOrDefault(x => x.Id == Details.PartnerId);
                if (partner != null && partner.CreditLimit.HasValue)
                {
                    decimal credit = PartnerBalanceResult?.Credit ?? 0M;
                    if (partner.CreditLimit.Value < credit)
                    {
                        string caption = this["Partner credit limit reached"];
                        string message = this[$"{{0}} partner has a credit limit at: {{1:#,##0.00}}{Environment.NewLine}Are you sure you want to continue?", partner.Fullname, partner.CreditLimit.Value];

                        if (!UserInteractionService.ShowMessage(caption, message, UserInteractionType.YesNo).GetValueOrDefault())
                            return false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
            return false;
        }

        if (!await base.OnSaveAsync())
            return false;

        decimal balance = PartnerBalanceToDate?.Balance ?? 0M;
        await _printingService.PrintInvoice(Details, balance);
        return true;
    }

    public ICommand SelectedLineAlternativeCommand => new MvxAsyncCommand(OnSelectedLineAlternativeCommandAsync, () => !IsBusy && CanEditSelectedLine);

    protected virtual async Task OnSelectedLineAlternativeCommandAsync()
    {
        string stockId = await NavigationService.Navigate<SelectStockAlternativeViewModel, Tuple<string, string>, string>(new Tuple<string, string>(SelectedLine.StockId, Details.WarehouseId));
        if (string.IsNullOrEmpty(stockId) || SelectedLine.StockId == stockId) return;

        Stock stocksCacheAsync = await GetFromStocksCacheAsync(stockId);
        SelectedLine.StockId = stocksCacheAsync.Id;
        SelectedLine.UnitId = stocksCacheAsync.UnitId;

        var currencyConvertion = Details.CurrencyConverter(stocksCacheAsync.CurrencyId);
        SelectedLine.Price = Details.GetDisplayAmount(stocksCacheAsync.Price * currencyConvertion.Multiplier / currencyConvertion.Divider);
        SelectedLine.CurrencyId = Details.DisplayCurrencyId;
    }

    public ICommand UpdatePaymentCommand => new MvxAsyncCommand(OnUpdatePaymentCommandAsync, () => !IsBusy && HasSaveAccess);

    private async Task OnUpdatePaymentCommandAsync()
    {
        try
        {
            var docCurId = Details.DocumentCurrencyId;

            var parameters = new IpdParams
            {
                SubTotal = Details.DocumentTotal,
                DiscountsTotal = Details.DocumentDiscountsTotal,
                PaymentsTotal = Details.DocumentPaymentsTotal,
                ChangesTotal = Details.DocumentChangesTotal,
                CanDebitCredit = Details.CanDebitCredit,
                DebitCreditLeftAmount = Details.DebitCreditLeftAmount
            };

            var result = await NavigationService.Navigate<InvoicePaymentDialogViewModel, IpdParams, IpdParams>(parameters);
            if (result == null) return;

            if (Details.DocumentDiscountsTotal != result.DiscountsTotal)
            {
                Details.Discounts.Clear();
                if (result.DiscountsTotal > 0M)
                {
                    Details.Discounts.Add(new InvoiceDiscount
                    {
                        Amount = result.DiscountsTotal,
                        Type = InvoiceDiscountType.Flat
                    });
                }
            }

            if (Details.DocumentPaymentsTotal != result.PaymentsTotal)
            {
                Details.Payments.Clear();
                if (result.PaymentsTotal > 0M)
                {
                    // Валюта платежа ВСЕГДА привязана к валюте документа (YUAN), а не калькулятора (USD)
                    Details.Payments.Add(new InvoicePayment { Amount = result.PaymentsTotal, CurrencyId = docCurId });
                }
            }

            if (Details.DocumentChangesTotal != result.ChangesTotal)
            {
                Details.Changes.Clear();
                if (result.ChangesTotal > 0M)
                {
                    Details.Changes.Add(new InvoicePayment { Amount = result.ChangesTotal, CurrencyId = docCurId });
                }
            }

            Details.DebitCreditLeftAmount = result.DebitCreditLeftAmount;
            RaisePropertyChanged(() => CanShowPartnerBalance);
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
        }
    }

    public ICommand RemovePartnerCommand => new MvxCommand(OnRemovePartnerCommand, () => !IsBusy && HasSaveAccess);

    private void OnRemovePartnerCommand()
    {
        Details.DebitCreditLeftAmount = false;
        Details.PartnerId = null;
    }

    public ICommand SelectPartnerCommand => new MvxAsyncCommand(OnSelectPartnerCommandAsync, () => !IsBusy && HasSaveAccess);

    private async Task OnSelectPartnerCommandAsync()
    {
        Details.PartnerId = await NavigationService.Navigate<ListViewModel<Partner>, string, string>(Details.PartnerId ?? Guid.Empty.ToString());
    }

    public ICommand SelectDepositoryCommand => new MvxAsyncCommand(OnSelectDepositoryCommandAsync, () => !IsBusy && HasSaveAccess);

    private async Task OnSelectDepositoryCommandAsync()
    {
        Details.DepositoryId = await NavigationService.Navigate<ListViewModel<Depository>, string, string>(Details.DepositoryId ?? Guid.Empty.ToString());
    }

    public bool CanSelectSource => HasSaveAccess && Details != null && Details.InvoiceType == InvoiceType.SalesReturn;

    public ICommand SelectSource => new MvxAsyncCommand(OnSelectSourceAsync, () => !IsBusy && CanSelectSource);

    private async Task OnSelectSourceAsync()
    {
        var stockActions = await NavigationService.Navigate<SelectSourceInvoiceViewModel, IEnumerable<StockAction>>();
        if (stockActions == null) return;

        var displayCurrencyConvertion = CurrencyConverter(Details.DisplayCurrencyId);

        foreach (var source in stockActions)
        {
            Stock stocksCacheAsync = await GetFromStocksCacheAsync(source.ActionStockId);
            decimal num = source.ActionPrice / displayCurrencyConvertion.Multiplier * displayCurrencyConvertion.Divider;

            InvoiceLine newLine = CreateNewLine(stocksCacheAsync, source.ActionExpense, stocksCacheAsync.UnitId, num, Details.DisplayCurrencyId);
            newLine.SourceId = source.ActionId;

            Details.Lines.Add(newLine);
            SelectedLine = newLine;
        }
    }

    public ICommand PrintCommand => new MvxAsyncCommand(OnPrintCommandAsync, () => !IsBusy && !IsDirty);

    protected virtual async Task OnPrintCommandAsync()
    {
        if (Details?.Lines == null || Details.Lines.Count == 0)
        {
            UserInteractionService.ShowMessage("Error", "Cannot print an empty invoice!");
            return;
        }

        decimal balance = PartnerBalanceToDate?.Balance ?? 0M;
        await _printingService.PrintInvoice(Details, balance, true);
    }

    public bool CanCreateAggregatedStockOrder => Details != null && Details.InvoiceType == InvoiceType.Purchase;

    public ICommand ToAggregatedStockOrderCommand => new MvxAsyncCommand(OnToAggregatedStockOrderCommandAsync, () => !IsBusy && !IsDirty && CanCreateAggregatedStockOrder);

    protected virtual Task OnToAggregatedStockOrderCommandAsync()
    {
        return NavigationService.Navigate<AggregatedStockOrderDetailsViewModel, AggregatedStockOrderDetailsViewModel.Params>(new AggregatedStockOrderDetailsViewModel.Params
        {
            WarehouseId = Details.WarehouseId,
            StockIds = Details.Lines.Select(x => x.StockId)
        });
    }

    public bool CanShowNewPrices => Details != null && Details.InvoiceType == InvoiceType.Purchase;

    public ICommand ShowNewPricesCommand => new MvxAsyncCommand(OnShowNewPricesCommandAsync, () => !IsBusy && !IsDirty && CanShowNewPrices);

    private Task OnShowNewPricesCommandAsync()
    {
        return NavigationService.Navigate<StockRepriceDialogViewModel, IEnumerable<StockRepriceRequest>>(Details.Lines.Select(x => new StockRepriceRequest
        {
            StockId = x.StockId,
            ReferencePrice = x.Price,
            ReferencePriceCurrencyId = x.CurrencyId
        }));
    }

    public ICommand SelectOfficeCommand => new MvxAsyncCommand(OnSelectOfficeAsync, () => !IsBusy && HasSaveAccess);

    private async Task OnSelectOfficeAsync()
    {
        Details.OfficeId = await NavigationService.Navigate<ListViewModel<Office>, string, string>(Details.OfficeId ?? Guid.Empty.ToString());
    }

    public new ICommand CloseCommand
    {
        get
        {
            return new MvxAsyncCommand(async () =>
            {
                await OnCloseAsync();
            }, () => !IsBusy);
        }
    }

    public override async Task<bool> OnCloseAsync()
    {
        bool isBrandNewAndEmpty = string.IsNullOrEmpty(ItemId)
                                  && (Details?.Lines == null || Details.Lines.Count == 0)
                                  && string.IsNullOrEmpty(Details?.PartnerId);

        if (isBrandNewAndEmpty)
        {
            this.IsDirty = false;
            await this.NavigationService.Close(this);
            BaseViewModel.RequestComponentCloseAction?.Invoke(this);
            return true;
        }

        if (!this.CheckCanClose())
        {
            return false;
        }

        this.IsDirty = false;
        await this.NavigationService.Close(this);
        BaseViewModel.RequestComponentCloseAction?.Invoke(this);
        return true;
    }
}