namespace TakiWebApi.Services;

/// Bildirim ve mesaj metinlerinde tutar: TRY için "₺460", diğerlerinde "460 AZN" (Migrations/017).
public static class MoneyText
{
    public static string Format(decimal amount, string? currency, string format = "0.##")
    {
        var cur = string.IsNullOrWhiteSpace(currency) ? "TRY" : currency.Trim().ToUpperInvariant();
        return cur == "TRY" ? "₺" + amount.ToString(format) : amount.ToString(format) + " " + cur;
    }
}
