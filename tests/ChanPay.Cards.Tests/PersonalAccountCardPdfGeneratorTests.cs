using System.Text;
using ChanPay.Cards;
using ChanPay.Web.Services;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig;
using ZXing;
using ZXing.SkiaSharp;

namespace ChanPay.Cards.Tests;

[TestClass]
public sealed class PersonalAccountCardPdfGeneratorTests
{
    private static readonly PersonalAccountCard Card = new("342", "さくら銀行員", "EVENT-春😀2026");

    [TestMethod]
    public void QrPayload_RoundTripsThroughWebParserWithoutChangingAccountIdentity()
    {
        var payload = PersonalAccountCardPdfGenerator.CreateQrPayload(Card);

        var parsed = InputValidation.ParseQr(payload);

        Assert.AreEqual(Card.EventCode, parsed.EventCode);
        Assert.AreEqual(Card.Nickname, parsed.Nickname);
        StringAssert.Contains(payload, "\"v\":1");
        StringAssert.Contains(payload, "\"eventCode\":");
        StringAssert.Contains(payload, "\"nickname\":");
    }

    [TestMethod]
    public void Generate_ProducesA6PdfWithEmbeddedFontAndExpectedText()
    {
        var pdf = new PersonalAccountCardPdfGenerator().Generate(Card);

        Assert.IsTrue(pdf.AsSpan().StartsWith("%PDF-"u8));
        using var document = PdfDocument.Open(pdf);
        var page = document.GetPage(1);
        Assert.HasCount(1, document.GetPages());
        Assert.AreEqual(105 * 72 / 25.4, page.Width, 0.6);
        Assert.AreEqual(148 * 72 / 25.4, page.Height, 0.6);
        StringAssert.Contains(page.Text, Card.AccountNumber);
        StringAssert.Contains(page.Text, Card.Nickname);
        StringAssert.Contains(page.Text, "お店・KioskでこのQRを読み取ります");

        var raw = Encoding.Latin1.GetString(pdf);
        StringAssert.Contains(raw, "/FontFile2");
        StringAssert.Contains(raw, "/ToUnicode");
        Assert.IsTrue(pdf.Length < 2_000_000, $"The PDF embeds more font data than expected: {pdf.Length:N0} bytes.");
    }

    [TestMethod]
    public void Generate_RenderedPdfQrDecodesToWebCompatibleIdentity()
    {
        var pdf = new PersonalAccountCardPdfGenerator().Generate(Card);
        using var bitmap = RenderPdf(pdf);
        var reader = new BarcodeReader
        {
            Options = new ZXing.Common.DecodingOptions
            {
                TryHarder = true,
                PossibleFormats = [BarcodeFormat.QR_CODE]
            }
        };

        var result = reader.Decode(bitmap);

        Assert.IsNotNull(result);
        var parsed = InputValidation.ParseQr(result.Text);
        Assert.AreEqual(Card.EventCode, parsed.EventCode);
        Assert.AreEqual(Card.Nickname, parsed.Nickname);
    }

    [TestMethod]
    public void Generate_ReissueRepresentsTheSameAccountInformation()
    {
        var generator = new PersonalAccountCardPdfGenerator();
        var first = DecodeRenderedQr(generator.Generate(Card));
        var reissued = DecodeRenderedQr(generator.Generate(Card));

        Assert.AreEqual(first.Text, reissued.Text);
        Assert.AreEqual(Card.EventCode, InputValidation.ParseQr(reissued.Text).EventCode);
        Assert.AreEqual(Card.Nickname, InputValidation.ParseQr(reissued.Text).Nickname);
    }

    [TestMethod]
    public void Generate_LongIdentityFailsExplicitlyWithoutTruncatingInput()
    {
        var nickname = new string('日', 500);
        var account = new PersonalAccountCard("101", nickname, Card.EventCode);

        var exception = Assert.ThrowsExactly<CardGenerationException>(() =>
            new PersonalAccountCardPdfGenerator().Generate(account));

        StringAssert.Contains(exception.Message, "上限");
        Assert.HasCount(500, nickname);
    }

    [TestMethod]
    public void Generate_NicknameWiderThanCardFailsWithoutClipping()
    {
        var account = Card with { Nickname = "さくら" + new string('日', 30) };

        var exception = Assert.ThrowsExactly<CardGenerationException>(() =>
            new PersonalAccountCardPdfGenerator().Generate(account));

        StringAssert.Contains(exception.Message, "印字幅");
        StringAssert.Contains(exception.Message, "変更されません");
    }

    [TestMethod]
    public void Generate_UnsupportedFontCharacterFailsExplicitlyOnlyForPrintedNickname()
    {
        var eventOnly = Card with { EventCode = "春イベント😀" };
        var account = Card with { Nickname = "さくら😀" };

        Assert.IsNotNull(new PersonalAccountCardPdfGenerator().Generate(eventOnly));
        var exception = Assert.ThrowsExactly<CardGenerationException>(() =>
            new PersonalAccountCardPdfGenerator().Generate(account));

        StringAssert.Contains(exception.Message, "表示できない文字");
        Assert.AreEqual("さくら😀", account.Nickname);
    }

    [TestMethod]
    public void Generate_InvalidUtf16FailsExplicitlyWithoutReplacingText()
    {
        var invalidEventCode = "EVENT\uD800";
        var invalidNickname = "名前\uDC00";
        var eventAccount = Card with { EventCode = invalidEventCode };
        var nicknameAccount = Card with { Nickname = invalidNickname };

        var eventException = Assert.ThrowsExactly<CardGenerationException>(() =>
            PersonalAccountCardPdfGenerator.CreateQrPayload(eventAccount));
        var nicknameException = Assert.ThrowsExactly<CardGenerationException>(() =>
            PersonalAccountCardPdfGenerator.CreateQrPayload(nicknameAccount));

        StringAssert.Contains(eventException.Message, "UTF-16");
        StringAssert.Contains(nicknameException.Message, "UTF-16");
        Assert.AreEqual(invalidEventCode, eventAccount.EventCode);
        Assert.AreEqual(invalidNickname, nicknameAccount.Nickname);
    }

    [TestMethod]
    public void Generate_OuterWhitespaceFailsInsteadOfChangingIdentity()
    {
        var account = Card with { Nickname = " さくら " };

        var exception = Assert.ThrowsExactly<CardGenerationException>(() =>
            new PersonalAccountCardPdfGenerator().Generate(account));

        StringAssert.Contains(exception.Message, "変更されません");
        Assert.AreEqual(" さくら ", account.Nickname);
    }

    private static SkiaSharp.SKBitmap RenderPdf(byte[] pdf)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("The PDF rendering test requires a desktop operating system.");
        using var stream = new MemoryStream(pdf);
#pragma warning disable CA1416 // RenderPdf performs the desktop-platform guard above.
        return Conversion.ToImage(stream, page: 0,
            options: new RenderOptions { Width = 1200, WithAspectRatio = true });
#pragma warning restore CA1416
    }

    private static Result DecodeRenderedQr(byte[] pdf)
    {
        using var bitmap = RenderPdf(pdf);
        var result = new BarcodeReader
        {
            Options = new ZXing.Common.DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] }
        }.Decode(bitmap);
        return result ?? throw new AssertFailedException("Rendered PDF QR was not decoded.");
    }
}
