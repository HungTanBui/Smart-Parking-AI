using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// A message that looks like a payment card number or its CVV is answered with a fixed text, never sent to the model nor kept
/// in the conversation: card data must only be typed on the payment page (PCI DSS keeps it off chat logs and model inputs).
/// </summary>
public static partial class PaymentCardGuard
{
    /// <summary>The fixed answer to a message that looks like card data: it asks the user to pay on the payment page instead.</summary>
    public const string Reply =
        "Vì an toàn, bạn đừng gửi số thẻ hay mã CVV trong khung chat nhé. Mình không lưu tin nhắn này. " +
        "Bạn chỉ nhập thông tin thanh toán trên trang thanh toán của SPACEIN.";

    // 13–19 digits with one separator between groups: space/dash as printed, but also dot, slash or underscore
    // (live test 26/11/2026: "4111.1111.1111.1111" reached the model 4 times out of 4)
    [GeneratedRegex(@"(?<!\d)\d(?:[\s./_-]?\d){12,18}(?!\d)")]
    private static partial Regex DigitRun();

    // On folded text: the CVV said in words ("3 số sau thẻ là 123", "mã bảo mật") is as sensitive as the word CVV
    [GeneratedRegex(@"\b(?:cvv|cvc|cvv2|cvc2|ma bao mat|(?:3|ba) (?:chu )?so (?:mat )?sau (?:cua )?the)\b")]
    private static partial Regex CvvWord();

    // Numbers that are not cards and pass Luhn one time in ten: booking codes (RES-20261104-000009), VN phones, plates (51A-123.45)
    [GeneratedRegex(@"\b[A-Za-z]{2,5}-\d{6,8}-\d{3,8}\b|(?<!\d)(?:\+?84|0)\d{9}(?!\d)|\b\d{2}[A-Za-z]{1,2}\d?[- ]?\d{3}\.?\d{2}\b")]
    private static partial Regex NotACard();

    /// <summary>
    /// Checks the message for card data after NFKC normalisation (full-width digits become ASCII): a Luhn-valid 13–19 digit run with
    /// common separators, or a CVV word, including the CVV said in words.
    /// </summary>
    /// <param name="message">The raw user message of the turn.</param>
    /// <returns>True when the message is treated as card data and must not reach the model or the history.</returns>
    public static bool LooksLikeCard(string message)
    {
        // NFKC turns full-width digits ("４１１１") into ASCII so they can't slip past the digit run
        var normalized = message.Normalize(System.Text.NormalizationForm.FormKC);
        return CvvWord().IsMatch(TextSearch.Fold(normalized)) ||
               DigitRun().Matches(NotACard().Replace(normalized, " | "))
                   .Any(m => IsLuhnValid(new string(m.Value.Where(char.IsAsciiDigit).ToArray())));
    }

    /// <summary>Luhn checksum used to tell a card number from an arbitrary run of digits.</summary>
    /// <param name="digits">The digits to test, with all separators already removed.</param>
    /// <returns>True when the length is 13–19 and the Luhn checksum passes.</returns>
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
