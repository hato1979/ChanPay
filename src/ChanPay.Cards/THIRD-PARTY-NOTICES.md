# Third-party notices

## Runtime dependencies

- **PDFsharp 6.2.4** — empira Software GmbH, MIT. Project: <https://github.com/empira/PDFsharp>, NuGet: <https://www.nuget.org/packages/PDFsharp/6.2.4>. The package's `PDFsharp.nuspec` declares `MIT`. Version 6.2.x is intentionally pinned; PDFsharp 6.5+ is not used because its licensing differs.
- **QRCoder 1.6.0** — Raffael Herrmann, MIT. Project: <https://github.com/codebude/QRCoder>, NuGet: <https://www.nuget.org/packages/QRCoder/1.6.0>. Its source license is included as `Licenses/QRCoder-MIT.txt`.
- **System.Security.Cryptography.Pkcs 8.0.2** — Microsoft, MIT. Explicitly pinned over PDFsharp's transitive 8.0.1 to apply the official security fixes referenced below. NuGet: <https://www.nuget.org/packages/System.Security.Cryptography.Pkcs/8.0.2>.

## Embedded font

- **Noto Sans JP** — copyright 2014-2021 Adobe, SIL Open Font License 1.1. The source variable font came from the official Google Fonts repository: <https://github.com/google/fonts/blob/main/ofl/notosansjp/NotoSansJP%5Bwght%5D.ttf> (metadata source: <https://github.com/google/fonts/blob/main/ofl/notosansjp/METADATA.pb>). To avoid shipping a large unused variable/font range, it was instantiated at weight 400 and subset with FontTools to Latin, punctuation, symbols, kana, Japanese punctuation, CJK Extensions A and the Unified CJK BMP ranges used by this card. No glyphs were redesigned; unsupported omitted characters are detected and rejected. Bundled SHA-256: `74F1DED3DB61D2B2D72AE982670EC812EDDBC5F4846496A3E309739741E8FA2A`. The OFL text is included as `Licenses/NotoSansJP-OFL.txt`. The font remains named Noto Sans JP, is not sold separately, and is distributed under OFL 1.1; PDF output receives PDFsharp's smaller document glyph subset.

## Test-only dependencies

- **PDFtoImage 6.0.0** — David Sungaila, MIT; renders PDFs with PDFium and SkiaSharp for the QR decoding test. NuGet: <https://www.nuget.org/packages/PDFtoImage/6.0.0>.
- **ZXing.Net 0.16.11** — Apache-2.0. NuGet: <https://www.nuget.org/packages/ZXing.Net/0.16.11>.
- **ZXing.Net.Bindings.SkiaSharp 0.16.14** — Apache-2.0. NuGet: <https://www.nuget.org/packages/ZXing.Net.Bindings.SkiaSharp/0.16.14>.
- **UglyToad.PdfPig 1.7.0-custom-5** — Apache-2.0. NuGet: <https://www.nuget.org/packages/UglyToad.PdfPig/1.7.0-custom-5>.

The referenced package and project license files apply to redistributed copies. Their NuGet package metadata was reviewed when selecting the exact versions. `System.Security.Cryptography.Pkcs 8.0.2` is also explicitly pinned because PDFsharp 6.2.4 resolves 8.0.1 transitively; 8.0.2 patches the Microsoft advisories GHSA-846f-f764-76mx and GHSA-2fmv-rv2c-59x7.
