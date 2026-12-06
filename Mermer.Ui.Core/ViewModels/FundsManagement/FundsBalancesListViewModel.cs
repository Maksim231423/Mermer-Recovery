using Mermer.Common.Settings;
using Mermer.Enterprise.Models;
using Mermer.FundsManagement.Models;
using Mermer.FundsManagement.Models.Extenders;
using Mermer.FundsManagement.Services;
using Mermer.Mvvm.Services;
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

public class FundsBalancesListViewModel :
  ListViewModelBaseWithFilterDate<FundsBalanceByTypeWithBalance>
{
    private readonly IConfigurator _configurator;
    private readonly IFundsBalancesRepository _repository;
    private readonly ILoginService _loginService;
    private string _depositoryId;
    private bool _loaded;
    private string _currencyId;

    public virtual string CurrencyId
    {
        get => this._currencyId;
        set
        {
            if (!this.SetProperty<string>(ref this._currencyId, value, nameof(CurrencyId)) || this.IsBusy)
                return;
            this.ApplyCustomCurrencyRate(); // Пересчет при изменении
        }
    }

    public Reference<Currency> Currencies { get; private set; }

    public FundsBalancesListViewModel(
        IMvxMessenger messenger,
        IConfigurator configurator,
        Reference<Depository> depositories,
        Reference<Currency> currencies,
        IFundsBalancesRepository repository,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService)
        : base(messenger, navigationService, userInteractionService)
    {
        this._configurator = configurator;
        this._repository = repository;
        this.Depositories = depositories;
        this.Currencies = currencies;
        try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }

        // Фильтруем удаленные валюты сразу при создании ViewModel
        if (this.Currencies != null)
        {
            this.Currencies.Filter = c => !c.IsDisabled;
        }
    }

    public virtual string DepositoryId
    {
        get => this._depositoryId;
        set
        {
            if (this._depositoryId == value) return;

            this._depositoryId = value;
            this.RaisePropertyChanged(nameof(DepositoryId));
            this.RaisePropertyChanged(nameof(DepositoryIds));

            if (this._loaded && !this.IsBusy)
            {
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
        }
    }

    public string[] DepositoryIds
    {
        get
        {
            // Если поле очищено (All Depositories) — берем все разрешенные кассы
            if (string.IsNullOrEmpty(this._depositoryId))
            {
                return this.Depositories?.List?
                    .Where(d => AccountSecurityHelper.CanRead(this._loginService, d.Id))
                    .Select(d => d.Id)
                    .ToArray() ?? Array.Empty<string>();
            }

            // Если выбрана конкретная касса
            if (AccountSecurityHelper.CanRead(this._loginService, this._depositoryId))
            {
                return new[] { this._depositoryId };
            }

            return new[] { "__NO_ACCESS__" };
        }
    }



    public Reference<Depository> Depositories { get; }

    protected override async Task PreLoad()
    {
        if (this.Currencies != null)
        {
            this.Currencies.Filter = c => !c.IsDisabled;
        }

        if (this.Depositories != null)
        {
            this.Depositories.Filter = d => !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id);
        }

        // 1. Сначала загружаем справочники касс и валют
        await Task.WhenAll(
            this.Depositories.Initialize(),
            this.Currencies.Initialize()
        );

        // 2. И только когда список касс готов — запускаем инициализацию плиток фильтров
        await base.PreLoad();

        if (!this._loaded)
        {
            // Считываем дефолтную кассу из настроек приложения
            var appSettings = this._configurator.GetConfig<AppSettings>();
            string defaultDepId = appSettings?.DefaultDepositoryId;

            if (!string.IsNullOrEmpty(defaultDepId) &&
                this.Depositories?.List != null &&
                this.Depositories.List.Any(d => d.Id == defaultDepId && !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id)))
            {
                this._depositoryId = defaultDepId;
            }
            else
            {
                this._depositoryId = null;
            }

            this.RaisePropertyChanged(nameof(DepositoryId));
            this.RaisePropertyChanged(nameof(DepositoryIds));
            this._loaded = true;
        }

        this.CurrencyId = null;
    }

    private void ApplyCustomCurrencyRate() => this.List = this.ApplyCustomCurrencyRate(this.List);

    private IEnumerable<FundsBalanceByTypeWithBalance> ApplyCustomCurrencyRate(IEnumerable<FundsBalanceByTypeWithBalance> list)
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

    protected override async Task<IEnumerable<FundsBalanceByTypeWithBalance>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var targetIds = this.DepositoryIds;
        if (targetIds == null || targetIds.Length == 0 || (targetIds.Length == 1 && targetIds[0] == "__NO_ACCESS__"))
            return Enumerable.Empty<FundsBalanceByTypeWithBalance>();

        string targetDepId = targetIds.Length == 1 ? targetIds[0] : null;

        var result = await this._repository.GetByTypeAsync(targetDepId, new DateTime?(from), new DateTime?(till));
        if (result == null) return Enumerable.Empty<FundsBalanceByTypeWithBalance>();

        var allowedSet = targetIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Оставляем только DepositoryId
        result = result.Where(x =>
            allowedSet.Contains(x.DepositoryId) &&
            AccountSecurityHelper.CanRead(this._loginService, x.DepositoryId)
        ).ToList();

        return ApplyCustomCurrencyRate(result);
    }

    protected override async Task<IEnumerable<FundsBalanceByTypeWithBalance>> GetFilteredListAsync(ListFilter filter)
    {
        var targetIds = this.DepositoryIds;
        if (targetIds == null || targetIds.Length == 0 || (targetIds.Length == 1 && targetIds[0] == "__NO_ACCESS__"))
            return Enumerable.Empty<FundsBalanceByTypeWithBalance>();

        string targetDepId = targetIds.Length == 1 ? targetIds[0] : null;

        DateTime? from = null;
        DateTime? till = null;

        if (filter is ListFilterByDate filterByDate)
        {
            from = filterByDate.From;
            till = filterByDate.Till.AddDays(1.0);
        }

        var result = await this._repository.GetByTypeAsync(targetDepId, from, till);
        if (result == null) return Enumerable.Empty<FundsBalanceByTypeWithBalance>();

        var allowedSet = targetIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Оставляем только DepositoryId
        result = result.Where(x =>
            allowedSet.Contains(x.DepositoryId) &&
            AccountSecurityHelper.CanRead(this._loginService, x.DepositoryId)
        ).ToList();

        return ApplyCustomCurrencyRate(result);
    }

    protected override async Task<IEnumerable<FundsBalanceByTypeWithBalance>> GetListAsync(params Expression<Func<FundsBalanceByTypeWithBalance, bool>>[] predicates)
    {
        return await this.GetFilteredListByDateAsync(this.DateFilterFrom, this.DateFilterTillInclusive);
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
        return this.NavigationService.Navigate<FundsActionsListViewModel, FundsActionsFilter>(new FundsActionsFilter()
        {
            DepositoryIds = new string[1]
            {
                this.SelectedItem.DepositoryId
            },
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
        return this.NavigationService.Navigate<FundsActionsListViewModel, FundsActionsFilter>(new FundsActionsFilter()
        {
            DepositoryIds = this.DepositoryIds,
            DateFrom = this.DateFilterFrom,
            DateTill = this.DateFilterTill
        });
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

    protected override Expression<Func<FundsBalanceByTypeWithBalance, bool>> GetDateFilter(
      DateTime from,
      DateTime till)
    {
        return x => true;
    }

    protected override async Task<int> CountListAsync(params Expression<Func<FundsBalanceByTypeWithBalance, bool>>[] predicates)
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