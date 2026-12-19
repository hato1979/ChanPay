# ChanPay.Cards

Azure-independent generation of one-page personal-account cards as PDF. The generated A6 portrait page contains the account number, Japanese nickname, and a large QR code. QR data is exactly `{ "v": 1, "eventCode": "...", "nickname": "..." }`, matching `ChanPay.Web.Services.InputValidation.ParseQr`.

The 8 mm minimum layout margin and 72 mm QR area are intended for A6 printing. The QR contains a standards-based four-module quiet zone; inputs that cannot produce a QR with a print-safe module size are rejected. Input is validated before PDF creation and is never truncated or rewritten. Invalid UTF-16, control characters, missing values, and QR-capacity violations produce `CardGenerationException`. Font glyphs are required only for the nickname, because the event code is encoded in the QR but is not printed on the card.

Noto Sans JP is embedded in this assembly and sub-set/embedded in generated PDFs. Runtime PDF generation makes no network calls and does not use host-installed fonts. See `THIRD-PARTY-NOTICES.md` and `Licenses/` for provenance and licenses.
