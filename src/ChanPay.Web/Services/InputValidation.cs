using System.Text.Json;
using System.Text.RegularExpressions;
using ChanPay.Web.Models;

namespace ChanPay.Web.Services;

public static partial class InputValidation
{
    public static bool IsPositiveAmount(string? value) => value is not null && AmountPattern().IsMatch(value);

    public static bool IsAccountNumber(string? value) => value is not null && AccountPattern().IsMatch(value);

    public static string FormatPoints(string? value) =>
        value is null || !long.TryParse(value, out var amount)
            ? $"{value ?? "不明"} ポイント"
            : $"{amount:N0} ポイント";

    public static string TransactionName(string kind) => kind switch
    {
        "opening" => "口座開設",
        "payment" => "決済",
        "salary" => "給与振込",
        "deposit" => "預入",
        "withdrawal" => "払戻",
        "reversal" => "取消",
        _ => kind
    };

    public static QrIdentity ParseQr(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var value) || value != 1 ||
            !root.TryGetProperty("eventCode", out var eventCode) || eventCode.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("nickname", out var nickname) || nickname.ValueKind != JsonValueKind.String)
            throw new JsonException("QRコードの形式が正しくありません。");

        var result = new QrIdentity(eventCode.GetString()!.Trim(), nickname.GetString()!.Trim());
        if (string.IsNullOrWhiteSpace(result.EventCode) || string.IsNullOrWhiteSpace(result.Nickname))
            throw new JsonException("QRコードに必要な情報がありません。");
        return result;
    }

    [GeneratedRegex("^[1-9][0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex AmountPattern();

    [GeneratedRegex("^[1-9][0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountPattern();
}
