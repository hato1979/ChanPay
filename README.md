# ChanPay
子供用の電子マネーごっこをするためのトイアプリです。

## ドキュメント

- [要件定義](docs/requirements.md)
- [基本設計](docs/design.md)
- [詳細設計](docs/detailed-design.md)
- [会話記録](docs/CopilotChat.md)
- [要件に関する会話整理](docs/CopilotChat-summary-requirements.md)

## 実装状況

Blazor画面と、イベント・セッション・口座・銀行権限・取引・履歴照会のアプリケーションサービスを実装しています。口座開設と決済・給与・預入・払戻・取消には、原子的な保存を前提とした競合・再試行制御とテスト用ストアがあります。共有するテスト用ストアでサービス間の結合試験も実施しています。個人口座カードのPDF生成も単独で実装しています。ただし、いずれも実際の保存先やAPIとは未接続です。

API、データ保存、認証の連携、履歴の永続化、実際の並行更新制御、Azureインフラは未実装で、画面から実際の取引やカード発行はできません。テスト用ストアは実際のデータベースの原子性を保証しません。口座開設とPDF生成の入力制約は未統合のため、口座開設に成功しても文字やサイズの制約でカードを生成できない場合があります。

.NET 11 SDKでテストを実行します。

```powershell
dotnet test .\ChanPay.slnx
```

カメラ制御の回帰テストにはNode.jsが必要です。

```powershell
node --test tests\ChanPay.Web.Tests\chanpay.test.js
```
