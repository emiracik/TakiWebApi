using System.Collections.Generic;
using TakiWebApi.Models;

namespace TakiWebApi.Data
{
    public interface IWalletRepository
    {
        Task<Wallet?> GetWalletByUserIdAsync(int userId);
        Task<List<WalletTransaction>> GetLastTransactionsAsync(int userId, int count = 10);
        Task AddTransactionAsync(WalletTransaction transaction);
        Task UpdateWalletBalanceAsync(int walletId, decimal newBalance, decimal totalIn, decimal totalOut);
        Task<Wallet> CreateWalletAsync(int userId);
        /// Yolculuk ücretini cüzdandan bir kez düşer (tek SQL işlemi; TripID tekil indeksi korur).
        /// type: "TripPayment" (yolculuk ücreti) ya da "CancellationFee" (iptal/gelmeme ücreti);
        /// ikisi de yolculuk başına bir kez (Migrations/014, 016 tekil indeksleri).
        Task<TripChargeResult> ChargeTripOnceAsync(int userId, int tripId, decimal amount, string type = "TripPayment");
    }

    public enum TripChargeResult
    {
        Charged,
        AlreadyCharged,
        InsufficientBalance
    }
}
