using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using QRCoder;

namespace ChanPay.Cards;

public sealed class PersonalAccountCardPdfGenerator
{
    public const double PageWidthMillimeters = 105;
    public const double PageHeightMillimeters = 148;
    public const double MinimumMarginMillimeters = 8;
    public const double QrAreaMillimeters = 72;
    public const int MaximumQrModules = 101;
    public const int MaximumQrPayloadBytes = 512;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Lazy<byte[]> FontData = new(LoadFont);
    private static readonly Lazy<TrueTypeCmap> Cmap = new(() => new TrueTypeCmap(FontData.Value));
    private static readonly Lock ResolverLock = new();

    public byte[] Generate(PersonalAccountCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        Validate(card);

        var payload = CreateQrPayload(card);
        using var qrData = CreateQr(payload);
        var modules = qrData.ModuleMatrix;
        if (modules.Count > MaximumQrModules)
            throw new CardGenerationException("QRコードが印刷サイズの上限を超えています。イベントコードまたはニックネームを短くしてください。");

        EnsureFontResolver();
        using var document = new PdfDocument();
        document.Info.Title = $"ChanPay 口座カード {card.AccountNumber}";
        document.Info.Subject = "ChanPay 個人口座カード";
        document.Info.Creator = "ChanPay.Cards";

        var page = document.AddPage();
        page.Width = XUnit.FromMillimeter(PageWidthMillimeters);
        page.Height = XUnit.FromMillimeter(PageHeightMillimeters);

        using (var graphics = XGraphics.FromPdfPage(page))
        {
            var labelFont = new XFont(EmbeddedFontResolver.FamilyName, 9, XFontStyleEx.Regular);
            var titleFont = new XFont(EmbeddedFontResolver.FamilyName, 16, XFontStyleEx.Regular);
            var accountFont = new XFont(EmbeddedFontResolver.FamilyName, 25, XFontStyleEx.Bold);
            var nameFont = new XFont(EmbeddedFontResolver.FamilyName, 16, XFontStyleEx.Bold);
            var nicknameWidth = graphics.MeasureString(card.Nickname, nameFont).Width;
            if (nicknameWidth > page.Width.Point - XUnit.FromMillimeter(MinimumMarginMillimeters * 2).Point)
                throw new CardGenerationException("ニックネームがカードの印字幅を超えています。短くしてください。情報は変更されません。");

            graphics.DrawString("チャンペイ 口座カード", titleFont, XBrushes.DarkRed,
                new XRect(0, XUnit.FromMillimeter(7).Point, page.Width.Point, XUnit.FromMillimeter(9).Point), XStringFormats.Center);
            graphics.DrawString("口座番号", labelFont, XBrushes.DimGray,
                new XRect(0, XUnit.FromMillimeter(18).Point, page.Width.Point, XUnit.FromMillimeter(5).Point), XStringFormats.Center);
            graphics.DrawString(card.AccountNumber, accountFont, XBrushes.Black,
                new XRect(0, XUnit.FromMillimeter(23).Point, page.Width.Point, XUnit.FromMillimeter(10).Point), XStringFormats.Center);
            graphics.DrawString(card.Nickname, nameFont, XBrushes.Black,
                new XRect(XUnit.FromMillimeter(MinimumMarginMillimeters).Point, XUnit.FromMillimeter(35).Point,
                    page.Width.Point - XUnit.FromMillimeter(MinimumMarginMillimeters * 2).Point,
                    XUnit.FromMillimeter(9).Point), XStringFormats.Center);

            DrawQr(graphics, modules, page.Width.Point, XUnit.FromMillimeter(51).Point, XUnit.FromMillimeter(QrAreaMillimeters).Point);
            graphics.DrawString("お店・KioskでこのQRを読み取ります", labelFont, XBrushes.DimGray,
                new XRect(0, XUnit.FromMillimeter(128).Point, page.Width.Point, XUnit.FromMillimeter(6).Point), XStringFormats.Center);

            var cardEdge = new XRect(XUnit.FromMillimeter(5).Point, XUnit.FromMillimeter(5).Point,
                page.Width.Point - XUnit.FromMillimeter(10).Point, page.Height.Point - XUnit.FromMillimeter(10).Point);
            graphics.DrawRectangle(new XPen(XColors.Firebrick, 0.8), cardEdge);
        }

        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }

    public static string CreateQrPayload(PersonalAccountCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        Validate(card);
        var payload = JsonSerializer.Serialize(new QrIdentity(1, card.EventCode, card.Nickname), JsonOptions);
        EnsureQrPayloadFits(payload);
        return payload;
    }

    private static void Validate(PersonalAccountCard card)
    {
        if (card.AccountNumber is not { Length: 3 } || !card.AccountNumber.All(char.IsAsciiDigit) ||
            !int.TryParse(card.AccountNumber, out var accountNumber) || accountNumber is < 101 or > 999)
            throw new CardGenerationException("口座番号は101から999までの3桁で指定してください。");
        ValidateText("イベントコード", card.EventCode, requireFontGlyphs: false);
        ValidateText("ニックネーム", card.Nickname, requireFontGlyphs: true);
    }

    private static void ValidateText(string label, string value, bool requireFontGlyphs)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new CardGenerationException($"{label}は空にできません。");
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw new CardGenerationException($"{label}の前後に空白は使用できません。口座情報は変更されません。");

        for (var index = 0; index < value.Length; index++)
        {
            Rune rune;
            var current = value[index];
            if (char.IsHighSurrogate(current))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index]))
                    throw new CardGenerationException($"{label}に正しくないUTF-16文字が含まれています。情報は変更されません。");
                rune = new Rune(current, value[index]);
            }
            else if (char.IsLowSurrogate(current))
            {
                throw new CardGenerationException($"{label}に正しくないUTF-16文字が含まれています。情報は変更されません。");
            }
            else
            {
                rune = new Rune(current);
            }

            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Surrogate)
                throw new CardGenerationException($"{label}に制御文字は使用できません。");
            if (requireFontGlyphs && !Cmap.Value.ContainsGlyph(rune.Value))
                throw new CardGenerationException($"{label}に埋め込みフォントで表示できない文字が含まれています (U+{rune.Value:X4})。");
        }
    }

    private static QRCodeData CreateQr(string payload)
    {
        EnsureQrPayloadFits(payload);
        try
        {
            using var generator = new QRCodeGenerator();
            return generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q, true);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw new CardGenerationException("指定された情報を印刷可能なQRコードに変換できません。情報は変更されません。", exception);
        }
    }

    private static void EnsureQrPayloadFits(string payload)
    {
        var length = Encoding.UTF8.GetByteCount(payload);
        if (length > MaximumQrPayloadBytes)
            throw new CardGenerationException($"QRコードの内容が上限を超えています（{length}/{MaximumQrPayloadBytes} UTF-8バイト）。情報は変更されません。");
    }

    private static void DrawQr(XGraphics graphics, List<BitArray> modules, double pageWidth, double y, double area)
    {
        const int quietZoneModules = 4;
        var totalModules = modules.Count + quietZoneModules * 2;
        var moduleSize = area / totalModules;
        var qrSize = moduleSize * totalModules;
        var x = (pageWidth - qrSize) / 2;

        graphics.DrawRectangle(XBrushes.White, x, y, qrSize, qrSize);
        for (var row = 0; row < modules.Count; row++)
        for (var column = 0; column < modules.Count; column++)
            if (modules[row][column])
                graphics.DrawRectangle(XBrushes.Black,
                    x + moduleSize * (column + quietZoneModules),
                    y + moduleSize * (row + quietZoneModules),
                    moduleSize, moduleSize);
    }

    private static void EnsureFontResolver()
    {
        if (GlobalFontSettings.FontResolver is EmbeddedFontResolver)
            return;

        lock (ResolverLock)
        {
            GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver(FontData.Value);
            if (GlobalFontSettings.FontResolver is not EmbeddedFontResolver)
                throw new InvalidOperationException("別のPDFフォントリゾルバーが設定済みのため、埋め込みフォントでの生成を保証できません。");
        }
    }

    private static byte[] LoadFont()
    {
        const string resourceName = "ChanPay.Cards.Assets.NotoSansJP.ttf";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"埋め込みフォント {resourceName} が見つかりません。");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private sealed record QrIdentity(int V, string EventCode, string Nickname);

    private sealed class EmbeddedFontResolver(byte[] font) : IFontResolver
    {
        public const string FamilyName = "Noto Sans JP";
        private const string RegularFace = "Noto Sans JP";
        private const string BoldFace = "Noto Sans JP Bold";

        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        {
            if (!string.Equals(familyName, FamilyName, StringComparison.OrdinalIgnoreCase))
                return null;
            return new FontResolverInfo(isBold ? BoldFace : RegularFace);
        }

        public byte[] GetFont(string faceName) => font;
    }
}
