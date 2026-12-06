using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Plugins.Messenger;
using Mermer.Common.Settings;
using Mermer.Enterprise.Models;
using Mermer.Finance.Spending.Models;
using Mermer.Finance.Spending.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Common;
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
using MvvmCross.Platform;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Finance.Spending;

public class ExpenseActionsListViewModel : ListViewModelBaseWithFilterDate<ExpenseAction>
{
    private readonly IConfigurator _configurator;
    private readonly IExpenseActionsRepository _repository;
    private List<object> _selectedDepositoryIds;
    private string _expenseId;
    private bool _loaded;
    private readonly ILoginService _loginService;

    public ExpenseActionsListViewModel(
        IMvxMessenger messenger,
        IConfigurator configurator,
        Reference<Expense> expenses,
        Reference<Depository> depositories,
        IExpenseActionsRepository repository,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService)
        : base(messenger, navigationService, userInteractionService)
    {
        this._configurator = configurator;
        this._repository = repository;
        this.Expenses = expenses;
        this.Depositories = depositories;
        this.Types = new LocalizedTransactionTypes("Repricing");
        try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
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
                this._selectedDepositoryIds = new List<object> { value };
            else
                this._selectedDepositoryIds = null;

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

    public string[] DepositoryIds
    {
        get
        {
            var list = this.SelectedDepositoryIds;
            if (list == null || !list.Any())
            {
                return this.Depositories?.List?
                    .Select(d => d.Id)
                    .Where(id => AccountSecurityHelper.CanRead(this._loginService, id))
                    .ToArray() ?? Array.Empty<string>();
            }

            var ids = new List<string>();

            foreach (var item in list)
            {
                if (item == null) continue;

                if (item is Mermer.Enterprise.Models.Depository dep)
                {
                    ids.Add(dep.Id);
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
                    return this.Depositories?.List?
                        .Select(d => d.Id)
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

    public virtual string ExpenseId
    {
        get => this._expenseId;
        set
        {
            if (!this.SetProperty<string>(ref this._expenseId, value, nameof(ExpenseId)))
                return;

            if (_loaded && !this.IsBusy)
            {
                this.Initialize();
            }
        }
    }

    public Reference<Expense> Expenses { get; }
    public Reference<Depository> Depositories { get; }
    public LocalizedTransactionTypes Types { get; }

    protected override async Task PreLoad()
    {
        this.Depositories.Filter = d => !d.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, d.Id);

        await Task.WhenAll(
            base.PreLoad(),
            Expenses.Initialize(),
            Depositories.Initialize()
        );

        if (!this._loaded)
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
                this._selectedDepositoryIds = null;
                this._depositoryId = null;
            }

            this._selectedDepository = null;
            this.RaisePropertyChanged(nameof(SelectedDepositoryIds));
            this.RaisePropertyChanged(nameof(DepositoryId));
            this.RaisePropertyChanged(nameof(SelectedDepository));
            this.RaisePropertyChanged(nameof(DepositoryIds));
            this._loaded = true;
        }

        _loaded = true;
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
        var depIds = this.DepositoryIds;
        if (depIds.Length == 1 && depIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(from, till, depIds, this.ExpenseId);
    }

    protected override async Task<int> CountFilteredListAsync(ListFilter filter)
    {
        var depIds = this.DepositoryIds;
        if (depIds.Length == 1 && depIds[0] == "__NO_ACCESS__")
            return 0;

        return await this._repository.CountAsync(null, null, depIds, this.ExpenseId);
    }

    protected override async Task<IEnumerable<ExpenseAction>> GetFilteredListByDateAsync(DateTime from, DateTime till)
    {
        var result = await this._repository.GetAsync(from, till, this.DepositoryIds, this.ExpenseId);
        return result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionDepositoryId));
    }

    protected override async Task<IEnumerable<ExpenseAction>> GetFilteredListAsync(ListFilter filter)
    {
        var result = await this._repository.GetAsync(null, null, this.DepositoryIds, this.ExpenseId);
        return result?.Where(x => AccountSecurityHelper.CanRead(this._loginService, x.ActionDepositoryId));
    }

    protected override Expression<Func<ExpenseAction, bool>> GetDateFilter(DateTime from, DateTime till) => throw new NotImplementedException();
    protected override Task<int> CountListAsync(params Expression<Func<ExpenseAction, bool>>[] predicates) => throw new NotImplementedException();
    protected override Task<IEnumerable<ExpenseAction>> GetListAsync(params Expression<Func<ExpenseAction, bool>>[] predicates) => throw new NotImplementedException();

    public ICommand SelectOrViewDetailsCommand
    {
        get
        {
            return new MvxAsyncCommand(this.OnSelectOrViewDetailsAsync, () => !this.IsBusy && this.SelectedItem != null);
        }
    }

    private Task OnSelectOrViewDetailsAsync()
    {
        return this.NavigationService.Navigate<DetailsViewModel<ExpenseSlip>, string>(this.SelectedItem.TransactionId);
    }
}