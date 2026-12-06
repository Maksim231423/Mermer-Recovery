using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.FundsManagement.Models;
using Mermer.Mvvm.Messages;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using MvvmCross.Core.Navigation;
using MvvmCross.Plugins.Messenger;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.FundsManagement;

public class CurrencyDetailsViewModel : DetailsViewModel<Currency>
{
    private readonly IMvxMessenger _messenger;

    public CurrencyDetailsViewModel(
        IRepository<Currency> repository,
        IListAuthorizer<Currency> authorizer,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService,
        IMvxMessenger messenger) // <-- Внедряем шину сообщений
        : base(repository, authorizer, navigationService, userInteractionService)
    {
        _messenger = messenger;
    }

    protected override async Task PostLoad()
    {
        await base.PostLoad();

        if (Details.Rates == null)
            Details.Rates = new ObservableCollection<CurrencyRate>();

        Details.PropertyChanged += Details_PropertyChanged;
    }

    private void Details_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != "IsDefault")
            return;

        if (this.Details.IsDefault)
        {
            this.Details.Rates = new ObservableCollection<CurrencyRate>
            {
                new CurrencyRate
                {
                    ValidFrom = DateTime.Today,
                    Multiplier = 1M,
                    Divider = 1M
                }
            };
        }
        else
        {
            this.Details.Rates = new ObservableCollection<CurrencyRate>();
        }
    }

    protected override async Task<bool> OnSaveAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Details.Name))
            {
                throw new Exception(this["Field '{0}' is required", this["Name"]]);
            }
        }
        catch (Exception ex)
        {
            UserInteractionService.ShowExceptionMessage(ex);
            return false;
        }

        bool succeed = await base.OnSaveAsync();

        if (succeed && Details != null)
        {
            // Уведомляем шину сообщений MvvmCross об изменении валюты
            _messenger?.Publish(new DocumentModified<Currency>(this, Details.Id));
        }

        return succeed;
    }
}