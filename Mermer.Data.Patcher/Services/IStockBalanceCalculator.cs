using System.Threading;
using System.Threading.Tasks;

namespace Mermer.Data.Postgres.Services;

public interface IStockBalanceCalculator
{
    /// <summary>
    /// Полностью пересчитывает таблицу stock_balances (для локальной миграции/Patcher).
    /// </summary>
    Task RecalculateAllBalancesAsync(CancellationToken cancellationToken = default);
}