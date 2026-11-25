using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// A message that looks like a payment card number or its CVV is answered with a fixed text, never sent to the model nor kept
/// in the conversation: card data must only be typed on the payment page (PCI DSS keeps it off chat logs and model inputs).
/// </summary>
public static partial class PaymentCardGuard
{
    public const string Reply =
        "Vì an toàn, bạn đừng gửi số thẻ hay mã CVV trong khung chat nhé. Mình không lưu tin nhắn này. " +
        "Bạn chỉ nhập thông tin thanh toán trên trang thanh toán của SPACEIN.";

    // 13–19 digits, optionally grouped by spaces or dashes as printed on the card
    [GeneratedRegex(@"(?<!\d)\d(?:[ -]?\d){12,18}(?!\d)")]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"\b(?:cvv|cvc|cvv2|cvc2)\b")]
    private static partial Regex CvvWord();

    // Numbers that are not cards and pass Luhn one time in ten: booking codes (RES-20261104-000009), VN phones, plates (51A-123.45)
    [GeneratedRegex(@"\b[A-Za-z]{2,5}-\d{6,8}-\d{3,8}\b|(?<!\d)(?:\+?84|0)\d{9}(?!\d)|\b\d{2}[A-Za-z]{1,2}\d?[- ]?\d{3}\.?\d{2}\b")]
    private static partial Regex NotACard();

    public static bool LooksLikeCard(string message) =>
        CvvWord().IsMatch(TextSearch.Fold(message)) ||
        DigitRun().Matches(NotACard().Replace(message, " | "))
            .Any(m => IsLuhnValid(new string(m.Value.Where(char.IsAsciiDigit).ToArray())));

    internal static bool IsLuhnValid(string digits)
    {
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i] - '0';
            if (i % 2 == 1 && (d *= 2) > 9) d -= 9;
            sum += d;
        }
        return digits.Length is >= 13 and <= 19 && sum % 10 == 0;
    }
}
