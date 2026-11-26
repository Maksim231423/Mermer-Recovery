// Decompiled with JetBrains decompiler
// Type: Mermer.Ui.Core.ViewModels.Finance.Spending.ExpenseSlipDetailsViewModel
// Assembly: Mermer.Ui.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: DC92D011-8413-44AC-9F10-F866D891CF66
// Assembly location: C:\Users\Admin\AppData\Local\Temp\Bofyhol\f9d7aa10a6\lib\net45\Mermer.Ui.Core.dll

using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using Mermer.Authorization.Services;
using Mermer.Enterprise.Models;
using Mermer.Finance.Spending.Models;
using Mermer.FundsManagement.Models;
using Mermer.Transactions.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.Services;
using Mermer.Ui.Core.ViewModels.Transactions;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Mvvm.Services;
using Mermer.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Mermer.Authorization.Enums;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Finance.Spending;

public class ExpenseSlipDetailsViewModel : 
  FundsTransactionDetailsViewModel<ExpenseSlip, ExpenseSlipLine>
{
  private readonly IPrintingService _printingService;

  public ExpenseSlipDetailsViewModel(
    IConfigurator configurator,
    ILoginService loginService,
    Reference<Expense> expenses,
    Reference<Currency> currencies,
    IPrintingService printingService,
    Reference<Depository> depositories,
    IRepository<ExpenseSlip> repository,
    IListAuthorizer<ExpenseSlip> authorizer,
    IMvxNavigationService navigationService,
    ITransactionCodeGenerationService codegentor,
    IUserInteractionService userInteractionService)
    : base(repository, authorizer, configurator, loginService, currencies, depositories, navigationService, codegentor, userInteractionService)
  {
    this._printingService = printingService;
    this.Expenses = expenses;
  }

  public Reference<Expense> Expenses { get; }

  protected override Task PreLoad() => Task.WhenAll(base.PreLoad(), this.Expenses.Initialize());

    protected override async Task PostLoad()
    {
        await base.PostLoad();

        // 1. Фильтрация выпадающего списка касс: только кассы с правом Operate
        // Для существующего документа разрешаем отображение кассы с правом Read
        Depositories.Filter = d => !d.IsDisabled && (AccountSecurityHelper.CanOperate(this.LoginService, d.Id) ||
            (!string.IsNullOrEmpty(ItemId) && d.Id == Details?.DepositoryId && AccountSecurityHelper.CanRead(this.LoginService, d.Id)));

        // 2. Для нового документа выбираем первую разрешенную кассу
        if (string.IsNullOrEmpty(ItemId))
        {
            if (string.IsNullOrEmpty(Details.DepositoryId) || !AccountSecurityHelper.CanOperate(this.LoginService, Details.DepositoryId))
            {
                var firstAllowed = Depositories?.List?.Where(Depositories.Filter).FirstOrDefault();
                Details.DepositoryId = firstAllowed?.Id;
            }
        }

        IEnumerable<string> usedExpenseIds = Details.Lines.Select(x => x.ExpenseId).Distinct();
        Expenses.Filter = x => !x.IsDisabled || usedExpenseIds.Contains(x.Id);

        Depositories?.RaisePropertyChanged("List");
        Details.RaisePropertyChanged("DisplayTotal");
    }

    protected override async Task<bool> OnSaveAsync()
    {
        try
        {
            // 1. Обязательно должна быть выбрана Касса (Depository)
            if (string.IsNullOrEmpty(Details.DepositoryId))
            {
                throw new Exception(this["Field '{0}' is required", this["Depository"]]);
            }

            // Защита: проверка прав на проведение операций по выбранной кассе
            if (!AccountSecurityHelper.CanOperate(this.LoginService, Details.DepositoryId))
            {
                throw new Exception("You do not have permission to operate with the selected depository.");
            }

            // 2. Документ не может быть пустым
            if (Details.Lines == null || !Details.Lines.Any())
            {
                throw new Exception(this["Document cannot be empty"]);
            }

            // 3. Проверка каждой строки в таблице
            foreach (var line in Details.Lines)
            {
                // Должна быть выбрана статья расходов (Expense)
                if (string.IsNullOrEmpty(line.ExpenseId))
                    throw new Exception(this["Field '{0}' is required", this["Expense"]]);

                // Сумма должна быть больше нуля
                if (line.Amount <= 0)
                    throw new Exception(this["Amount must be greater than zero"]);

                // Валюта обязательна
                if (string.IsNullOrEmpty(line.CurrencyId))
                    throw new Exception(this["Field '{0}' is required", this["Currency"]]);
            }
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
            return false; // Блокируем сохранение
        }

        // Оригинальная логика сохранения
        if (!await base.OnSaveAsync())
            return false;

        // Оригинальная логика автоматической печати после успешного сохранения
        await _printingService.PrintExpenseSlip(Details);
        return true;
    }

    public ICommand PrintCommand
  {
    get
    {
      return (ICommand) new MvxAsyncCommand(new Func<Task>(this.OnPrintCommandAsync), (Func<bool>) (() => !this.IsBusy && !this.IsDirty));
    }
  }

  protected virtual async Task OnPrintCommandAsync()
  {
    ExpenseSlipDetailsViewModel detailsViewModel = this;
    await detailsViewModel._printingService.PrintExpenseSlip(detailsViewModel.Details, true);
  }
}
