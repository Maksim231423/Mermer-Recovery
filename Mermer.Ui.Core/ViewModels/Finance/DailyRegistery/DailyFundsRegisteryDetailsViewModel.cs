// Decompiled with JetBrains decompiler
// Type: Mermer.Ui.Core.ViewModels.Finance.DailyRegistery.DailyFundsRegisteryDetailsViewModel
// Assembly: Mermer.Ui.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: DC92D011-8413-44AC-9F10-F866D891CF66
// Assembly location: C:\Users\Admin\AppData\Local\Temp\Bofyhol\f9d7aa10a6\lib\net45\Mermer.Ui.Core.dll

using Mermer.Authorization.Services;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Enterprise.Models;
using Mermer.Finance.DailyRegistery.Models;
using Mermer.FundsManagement.Models;
using Mermer.Mvvm.Services;
using Mermer.Services;
using Mermer.Transactions.Services;
using Mermer.Ui.Core.Helpers;
using Mermer.Ui.Core.ViewModels.Transactions;
using MvvmCross.Core.Navigation;
using System;
using System.Linq;
using System.Threading.Tasks;
using Mermer.Authorization.Enums;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Finance.DailyRegistery;

public class DailyFundsRegisteryDetailsViewModel :
  FundsTransactionDetailsViewModel<DailyFundsRegistery, DailyFundsRegisteryLine>
{
    public DailyFundsRegisteryDetailsViewModel(
        IRepository<DailyFundsRegistery> repository,
        IListAuthorizer<DailyFundsRegistery> authorizer,
        IConfigurator configurator,
        ILoginService loginService,
        Reference<Currency> currencies,
        Reference<Depository> depositories,
        IMvxNavigationService navigationService,
        ITransactionCodeGenerationService codegentor,
        IUserInteractionService userInteractionService)
        : base(repository, authorizer, configurator, loginService, currencies, depositories, navigationService, codegentor, userInteractionService)
    {
    }

    protected override async Task PostLoad()
    {
        await base.PostLoad();

        // 1. Фильтрация выпадающего списка касс: только доступные для проведения операций
        // Для существующего документа сохраняем видимость выбранной кассы при наличии CanRead
        Depositories.Filter = d => !d.IsDisabled && (AccountSecurityHelper.CanOperate(this.LoginService, d.Id) ||
            (!string.IsNullOrEmpty(ItemId) && d.Id == Details?.DepositoryId && AccountSecurityHelper.CanRead(this.LoginService, d.Id)));

        // 2. Для новой записи подставляем первую разрешенную кассу
        if (string.IsNullOrEmpty(ItemId))
        {
            if (string.IsNullOrEmpty(Details.DepositoryId) || !AccountSecurityHelper.CanOperate(this.LoginService, Details.DepositoryId))
            {
                var firstAllowed = Depositories?.List?.Where(Depositories.Filter).FirstOrDefault();
                Details.DepositoryId = firstAllowed?.Id;
            }
        }

        Depositories?.RaisePropertyChanged("List");
    }

    protected override async Task<bool> OnSaveAsync()
    {
        try
        {
            // 1. Обязательно должна быть указана Касса (Depository)
            if (string.IsNullOrEmpty(Details.DepositoryId))
            {
                throw new Exception(this["Field '{0}' is required", this["Depository"]]);
            }

            // 2. Проверка прав на проведение операций по выбранной кассе
            if (!AccountSecurityHelper.CanOperate(this.LoginService, Details.DepositoryId))
            {
                throw new Exception("You do not have permission to use the selected depository.");
            }

            // 2. Документ реестра не может быть пустым
            if (Details.Lines == null || !Details.Lines.Any())
            {
                throw new Exception(this["Document cannot be empty"]);
            }

            // 3. Проверка каждой строки в таблице
            foreach (var line in Details.Lines)
            {
                // Валюта является обязательной для каждой строки реестра
                if (string.IsNullOrEmpty(line.CurrencyId))
                {
                    throw new Exception(this["Field '{0}' is required", this["Currency"]]);
                }
            }
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
            return false;
        }

        return await base.OnSaveAsync();
    }
}
