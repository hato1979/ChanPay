# Azureデプロイ計画

> **状態:** Validated（アプリ公開済み）
>
> 対象は`ChanPay`／Japan Eastです。ユーザーによるBicepの手動デプロイ後、APIとWebを公開し、基本的な接続を確認しました。what-ifには変更候補と解析不能な権限が残るため、Bicepの再デプロイは行っていません。

作成日：2026-12-17

---

## 1. プロジェクト概要

**目的：** 子ども向けの小規模なイベント用ポイントアプリChanPayのAzureインフラを準備します。確定済みの対象技術は、.NET 11 Blazor、.NET 11 ASP.NET、フロントエンドとバックエンドをホストするAzure Functions Flex Consumption、Cosmos DB Free Tier、Bicepです。

**作業区分：** 既存アプリのAzure対応 — アプリケーションとBicep構成を準備しています。

**現在の準備状況：** APIと静的ホストを公開し、画面・API・Cosmos DBの基本的な接続を確認しました。ブラウザーでの一連の業務操作、性能、監視は未検証です。

---

## 2. 要件と前提

| 項目 | 内容 |
|------|------|
| 分類 | POC／イベント試行（トイアプリの要件から置いた前提） |
| 規模 | 小規模。約40口座を性能検討の目安とし、システム上限とはしません |
| 予算 | コスト最優先。利用資格があればCosmos DB Free Tierを利用します。Functions、Storage、監視には別途費用が発生する可能性があります |
| コンプライアンス | 特定の規制要件は記録されていません。Japan Eastが指定されていますが、日本国内限定のデータ保存が要件として確定したわけではありません |
| サブスクリプション | `ChanPay`を使用します。Azure CLIで認証済みであり、有効かつ既定のサブスクリプションであることを確認済みです |
| リージョン | ユーザー指定の`japaneast`（Japan East）を使用します。Flex Consumptionの.NET 11 isolatedランタイムは一覧にあり、Cosmos DBの地域状態もオンラインです。Flexの実クォータ・実容量は未確認です |
| 既存のCosmos DB Free Tier | サブスクリプション内のCosmos DBアカウント一覧は0件でした。Free Tierは1サブスクリプション1アカウントまでですが、新規作成時の利用資格は未確定です |
| アーキテクチャの希望 | `docs/requirements.md`の要件どおりBicepを使用します |

### 重要な制約

- `admin`／イベントコード／ニックネームによる認証は、意図されたトイアプリ向けの仕組みです。実際の金銭を扱う用途や一般公開の本番運用には適しません。
- 対応している範囲でCosmos DBのキー認証を無効にし、サービス間アクセスにはマネージドIDを使います。ソース、デプロイ出力、ブラウザー資産、ログに秘密情報を含めません。
- Cosmos DBは単一リージョンとし、必要性が確認されない有料サービスは追加しません。診断データの保持期間を制限し、監視データの取り込み費用も確認します。
- この計画作業ではAzureリソースを作成していません。

---

## 3. 検出したコンポーネント

| コンポーネント | 種別 | 技術 | パス／状況 |
|----------------|------|------|-----------|
| ChanPay Web | フロントエンド | .NET 11 Blazor WebAssembly | `src/ChanPay.Web` |
| ChanPay Domain / Application | 業務ロジック | .NET 11 | `src/ChanPay.Domain`、`src/ChanPay.Application` |
| ChanPay API | API | .NET 11 ASP.NET／Functions分離ワーカー | `src/ChanPay.Api` |
| ChanPay Static Host | フロントエンドホスティング | Functions Flex Consumption HTTPトリガー | `src/ChanPay.StaticHost`。Azureでの配信検証は未実施 |
| ChanPayの永続化 | データベース | Azure Cosmos DB for NoSQL | `src/ChanPay.Persistence`。実環境結合試験は未実施 |
| Azureインフラ | IaC | Bicep | `infra/main.bicep`とモジュール |

---

## 4. デプロイ方式の選択

**選択：** Bicep

**理由：** `TECH-07`でBicepの使用が明示され、既存設計でもBicepによるデプロイを想定しています。インフラ変更はアプリケーションの実装作業と分離します。Functions用インフラを生成する前に、Azure PrepareスキルのFunctions構成・テンプレートの指針に従い、現行のBicepスキーマも確認します。これらを確認せずにテンプレートを手書きしません。

---

## 5. 提案するアーキテクチャ

**構成方式：** サーバーレス

| コンポーネント | Azureサービス | 提案SKU／構成 |
|----------------|---------------|---------------|
| Blazor静的フロントエンドホスト | Azure Functions Flex Consumption | Linux、FC1、.NET 11 isolated。アプリとプランを1つずつ構成します。静的ファイルのルーティング、キャッシュ、応答動作はPoCで合格する必要があります |
| 業務API | Azure Functions Flex Consumption | Linux、FC1、.NET 11 isolated。フロントエンドとは別のアプリとプランにします |
| Functionsホスト／デプロイ用ストレージ | Azure Storage | 初期案では各Function Appに1つずつ、計2つのストレージアカウントを用意します。対応している範囲でマネージドIDを使い、パブリックアクセスを適切に制限します |
| アプリケーションデータ | Azure Cosmos DB for NoSQL | 単一リージョン、Strong整合性、共有400 RU/s、Free Tierを有効化。現行実装に合わせて`/partition`コンテナーを1つ作成します |
| アプリケーションID | ユーザー割り当てマネージドID | フロントエンドとAPIに別々のIDを割り当てます。必要最小限のStorage権限を付与し、Cosmos DBデータプレーン権限はAPIのIDだけに付与します |
| 診断 | Application Insights、Log Analytics | ワークスペースと監視コンポーネントを共有します。イベントコード、ニックネーム、セッションID、QRペイロード、取引詳細をログから除外し、保持期間を制限します |
| リソースのグループ化 | Azure Resource Group | 対象環境用に1つ作成します |

**シークレット：** 初期案では、マネージドIDを利用しアプリケーションシークレットも不要なため、Key Vaultは設けません。必要なサービスでIDベースのアクセスができない場合は再検討します。

**ネットワーク：** HTTPSのみを使用します。APIのCORSはデプロイしたフロントエンドのオリジンに限定します。イベント用ブラウザーに必要な範囲でのみパブリックアクセスを許可し、コスト最優先の初期構成にはPrivate Endpointを含めません。

**データ整合性：** 現行実装は全イベントのデータを単一論理パーティション`app`に保存し、採番・口座開設を含む処理で同一コンテナーのトランザクションを使用します。イベント別パーティションは要件上の候補であり、現行実装とは異なります。単一パーティションの容量・スループットと整合性は実環境結合試験が必要です。

**公開前の設定：** 静的Web資産の`wwwroot/appsettings.json`に、Bicep出力`SERVICE_API_BASE_URL`を`ApiBaseUrl`として設定してから静的ホストの公開パッケージに含めます。リポジトリの既定値`/api/v1/`のままでは別ホストのAPIに接続できません。公開後にJSONを書き換える場合、同梱される`appsettings.json.br`と`appsettings.json.gz`も更新するかパッケージから除外してください。古い圧縮版が優先されると設定変更が反映されません。APIはフロントのHTTPSオリジンだけをCORSで許可します。実際のホスト名とCORS、UAMI・Storage・Cosmos権限の反映はデプロイ後に検証が必要です。

---

## 6. プロビジョニング上限の確認表

2026-12-18に`ChanPay`で調査し、必要なプロバイダーを登録後に再確認しました。Resource Managerの一覧はリソースグループ0件、リソース0件、Storageアカウント0件、Cosmos DBアカウント0件でした。作成後の数はこの一覧と計画数に基づく見込みで、実際に作成できる保証ではありません。公式上限とサブスクリプション固有の実測クォータを区別して記載します。

| リソースの種類 | 作成予定数 | 作成後の合計 | 上限／クォータ | 備考 |
|----------------|------------|--------------|----------------|------|
| Microsoft.Resources/resourceGroups | 1 | 1 | 公式上限980／サブスクリプション | 現在0件。数の上では予定数が収まる |
| Microsoft.Web/serverfarms（Flex Consumption） | 2 | 2 | 未確認 | 現在0件。Japan Eastの.NET 11 isolated／FC1はランタイム一覧にあるが、メモリクォータと実容量は未確認 |
| Microsoft.Web/sites（Function Apps） | 2 | 2 | 未確認 | 現在0件。プラン・アプリをそれぞれ2つ作成予定 |
| Microsoft.Storage/storageAccounts | 2 | 2 | 実クォータ250／Japan East／サブスクリプション | `az quota list`・`az quota usage show`・Storageのusage照会で上限250、使用0を確認。予定2件は数の上で十分 |
| Microsoft.DocumentDB/databaseAccounts | 1 | 1 | 実クォータ未確認。Free Tierは1件／サブスクリプション | 現在0件。Japan Eastはオンラインでサブスクリプションの通常アクセスが許可されている。Free Tier利用資格と実際の作成可否は未確定 |
| Microsoft.Insights/components | 1 | 1 | 未確認 | 現在0件。監視費用と実際の作成可否は未確認 |
| Microsoft.OperationalInsights/workspaces | 1 | 1 | 未確認 | 現在0件。監視費用と実際の作成可否は未確認 |
| Microsoft.ManagedIdentity/userAssignedIdentities | 2 | 2 | 未確認 | 現在0件。実際の作成可否と権限は未確認 |
| Microsoft.Authorization/roleAssignments | 複数 | 2＋予定数 | 公式上限5,000／サブスクリプション | 現在2件。追加数は未確定。権限は未確認 |

### 容量確認の状況

ここでいう容量は、予定するAzureリソースを作成・利用できる余地を指します。サブスクリプションやリージョンごとの利用上限（クォータ）と現在の使用量、Japan Eastでのサービス提供・実際の空き状況を確認します。Cosmos DB Free Tierの利用資格も別途確認します。

- `az functionapp list-flexconsumption-runtimes`はJapan Eastで`.NET 11 isolated`・`FC1`を返しました。これはランタイムの一覧上の提供確認であり、実際のデプロイ容量の保証ではありません。戻り値にはこのランタイムの`appInsights:false`が含まれるため、その意味と計画するApplication Insights構成への影響を別途検証します。
- ユーザー依頼により`Microsoft.Quota`、`Microsoft.Web`、`Microsoft.Storage`、`Microsoft.DocumentDB`、`Microsoft.ManagedIdentity`、`Microsoft.OperationalInsights`、`Microsoft.Insights`、`Microsoft.App`を登録し、すべて`Registered`を確認しました。Azureリソースの作成・デプロイは行っていません。
- 登録後、Storageは実クォータ250・使用0を確認しました。Webの`az quota list`は67項目を返しましたが、Flex Consumption共有メモリクォータに該当する項目はありませんでした。別のWeb地域usage照会にもFC1の項目がなく、Flexの実クォータと使用量は未取得です。公式資料の既定値をこのサブスクリプションの実測値として扱いません。
- Cosmos DBのJapan Eastは`Online`で、サブスクリプションの通常アクセスは許可されています。Cosmos DBの`az quota list`は登録後も`BadRequest`でした。Cosmos DBアカウントは0件ですが、Free Tierの利用資格と作成時の確実な適用は未検証です。
- Azure Policy割り当て一覧は、継承元と子スコープを含めて0件でした。アクセス可能な範囲の読み取り結果であり、将来のポリシー変更やすべてのデプロイ制約がないことの保証ではありません。
- 公開資料上のResource Group上限は980、ロール割り当て上限はサブスクリプション当たり5,000です。サブスクリプション固有クォータの確認と同一視しません。

**状況：実行可能と断定できません。** Storageの予定2件はクォータ内、Cosmos DB地域はオンラインですが、Flexの共有メモリクォータ、実際のデプロイ容量、Free Tier利用資格、各リソース作成権限、アプリの実環境動作は未検証です。調査に必要なローカルAzure CLIの`quota`拡張機能は追加済みです。

---

## 7. 実行チェックリスト

### フェーズ1：計画
- [x] ワークスペースと現在の実装状況を確認
- [x] 要件を記録し、確定事項と仮定を区別
- [x] 提案するリソース一覧を作成
- [x] Azure CLIでサブスクリプション`ChanPay`が有効かつ既定であることを確認
- [x] リージョンとしてJapan Eastを選択
- [x] Japan Eastの.NET 11 isolated／FC1ランタイム一覧と、現在見えるAzure Policy割り当てを確認
- [x] 計画・調査に必要なプロバイダーを登録し、登録状態を確認
- [x] Japan EastのStorageアカウント実クォータと使用数を確認
- [ ] Flexの共有メモリクォータ・地域実容量、リソース作成権限、Cosmos DB Free Tier利用資格を確認
- [x] Functionsの構成・テンプレート指針とBicepスキーマ・ベストプラクティスを確認
- [ ] 容量確認表を完了
- [x] 計画に基づくBicep実装の依頼を受領（デプロイの承認ではない）

### フェーズ2：実行（デプロイしない準備作業）
- [x] API、Cosmos DB永続化、Functions静的ホストを実装（Azure実環境での試験は未実施）
- [x] `infra/`にBicepインフラとパラメーターを生成
- [x] Bicepをローカルでコンパイル／lint
- [x] 計画の状態を`Ready for Validation`に更新

### フェーズ3：検証（アプリ公開前）
- [x] ローカルコンパイル・スナップショットとAzureの静的テンプレート検証を実施
- [x] Azureのプロバイダー検証とwhat-ifを再実行し、解析不能な権限を実リソースで確認
- [x] アプリ公開に必要な検証結果を記録
- [x] 計画の状態を`Validated`に更新（アプリ公開のみ）

### フェーズ4：デプロイ
- [x] Bicepはユーザーが手動デプロイし、成功状態を確認
- [x] 既存インフラとwhat-ifの変更候補を確認（Bicepの再デプロイはしない）
- [x] APIと静的ホストを公開し、基本的な動作を確認

### 検証記録（2026-12-18）

- `az bicep build --file infra/main.bicep --stdout`および`az bicep build-params --file infra/main.bicepparam --stdout`：成功、Bicepの診断なし。
- Bicepデプロイスナップショット：診断0件。FC1プラン・Function App・LRSストレージ各2、Cosmosアカウント・データベース・コンテナー各1、マネージドID2を確認。`/partition`、TTL `-1`、400 RU/s、Storage共有キー無効、両アプリの.NET 11／HTTPSを確認。
- `az deployment sub validate --validation-level Template`：成功。静的検証のみであり、プロバイダー、権限、実容量は検証していません。
- `az deployment sub validate`、`--validation-level ProviderNoRbac`、`az deployment sub what-if`：MFA未認証のためAzureが`rg-chanpay`の検証を拒否。リソースは作成していません。MFAを満たす再認証後に再試行が必要です。
- `dotnet build ChanPay.slnx --no-restore`：成功。`dotnet test ChanPay.slnx --no-build --no-restore`：206件成功。Visual Studioのビルドツールは既存ソリューションのターゲット解決エラーでしたが、CLIビルドは成功しました。
- Azure Policyの一覧：アクセス可能な範囲で0件。Free Tier資格、Flexメモリクォータ、実際の作成・実行可否、監視への機微情報混入およびApplication Insights対応は引き続き未検証です。
- 23時台のデプロイ依頼後に再試行：Bicepとパラメーターのコンパイルは成功。`az deployment sub validate`と`az deployment sub what-if`はいずれもMFA未認証で拒否。デプロイコマンドは実行していません。
- MFA完了の連絡後に再試行：コンパイルは成功しましたが、Azureのプロバイダー検証とwhat-ifは引き続きMFA未認証として拒否されました。現在のCLIの認証コンテキストではパスワード認証のみが示され、MFAが反映されていません。デプロイは未実施です。
- 23:23以降、再認証完了の連絡後に`az deployment sub validate`と`az deployment sub what-if`を`ChanPay`・`japaneast`で再実行しましたが、いずれもMFA要件により`rg-chanpay`の検証を拒否されました。CLIが使用するResource Managerトークンは日本時間23:08発行で、認証方式にはパスワードのみが示されました。ユーザーのMFA完了自体を否定するものではありません。デプロイは未実施です。

### 検証記録（2026-12-19、アプリ公開前）

- ユーザーによるBicep手動デプロイは`Succeeded`。Function App 2件は`Running`で.NET 11 isolated、HTTPS、ユーザー割り当てIDとデプロイ用Blobコンテナーを確認。Cosmos DBは`Succeeded`、Strong、Free Tier有効。
- `az bicep build`と`az bicep build-params`、`az deployment sub validate`は成功。`az deployment sub what-if --result-format FullResourcePayloads`は成功しましたが18件の変更候補と6件の`Unsupported`を報告しました。後者はIDの評価に依存するロール割り当てで、APIとWebのBlob・監視権限、APIのCosmos管理・データ権限を直接確認しました。変更候補を適用する操作は行いません。
- APIのCORSはWebのHTTPSオリジンを許可。参照可能なAzure Policy割り当ては0件。`dotnet build ChanPay.slnx --no-restore -m:1`と`dotnet test ChanPay.slnx --no-build --no-restore -m:1`は成功、テスト206件成功。Visual Studioビルドは既存のターゲット解決エラーでした。
- アプリケーション公開前の実接続、性能、監視は未検証。Bicepの再デプロイにはwhat-ifの変更候補を別途確認する必要があります。
- 起動不具合の修正後、`az deployment sub validate`と`az deployment sub what-if --result-format FullResourcePayloads`は成功。what-ifには引き続き変更候補と6件の`Unsupported`があるため、インフラは変更しません。静的ホストの回帰テスト5件とRelease公開ビルドは成功し、公開資産のローカル配信をEdgeで表示できることを確認しました。
- 00:47以降、カードPDFの403修正について、`dotnet test tests\ChanPay.Api.Tests\ChanPay.Api.Tests.csproj --no-restore -m:1`は10件成功、`dotnet build src\ChanPay.Api\ChanPay.Api.csproj -c Release --no-restore -m:1`は警告・エラーなし。Visual Studioのビルドは既存のMSB4057で失敗しました。
- 同日、Bicep検証スクリプトでコンパイル、`az deployment sub validate`、what-ifが成功し、継承元と子スコープを含む参照可能なPolicy割り当ては0件。what-ifを構造化出力で確認したところ、リソース単位でModify 18、NoChange 2、Ignore 1、Unsupported 6でした。スクリプトのCreate／Modify／Delete件数はプロパティ差分も数えるためリソース件数ではありません。インフラは変更せずAPIアプリのみ公開します。

### 公開・検証記録（2026-12-19）

- Release公開したAPIと静的ホストを`az functionapp deployment source config-zip`で既存のFunction Appへ公開し、両方成功。Webの公開ZIPには実際のAPI URLを設定し、古い圧縮済み設定ファイルを含めていません。
- Webの`/`、`/store`、Blazor JavaScript、設定ファイルはHTTP 200、存在しない静的ファイルは404。Webの設定にAPI URLが反映され、APIのCORSプリフライトは204でWebオリジンを許可。
- 存在しないイベントによるログインは期待どおり401で、Cosmos DBの読み取りを確認。管理者セッションの作成は200、ログアウトは204、その後のセッションは401で、Cosmos DBへの一時セッションの書き込み・削除も確認しました。
- Web：`https://func-web-tsjajly5ru2mm.azurewebsites.net/`。API：`https://func-api-tsjajly5ru2mm.azurewebsites.net/api/v1/`。ブラウザーでの業務操作全体、性能、監視は未検証です。
- 起動障害への対応：HTMLにimport mapがなく、フィンガープリント付きランタイムへ解決できなかったため、404で起動が止まっていました。import mapを追加し、未生成のCSS参照を削除、フィンガープリントのない起動スクリプトを再検証可能なキャッシュ設定に変更してWebを再公開しました。Azure上のEdgeヘッドレスでホーム画面のお店・銀行・Kioskが表示され、API設定・ランタイム配信も確認しました。
- カードPDFの403対応：管理者を不当に拒否する認可条件を修正し、APIのみ再公開しました。既存の個人口座に対する管理者の取得が修正前は403、公開後は200・`application/pdf`・PDF署名ありであることを確認し、確認用セッションはログアウトしました。既存の口座や取引は変更していません。ブラウザーでのPDF表示・印刷は未確認です。

---

## 8. 生成予定ファイル

| ファイル | 用途 | 状況 |
|----------|------|------|
| `.azure/plan.md` | Azureデプロイ計画 | 作成済み |
| `infra/main.bicep` | サブスクリプションスコープのエントリーポイント | 作成済み |
| `infra/app/*.bicep` | Functions・Cosmos・権限等のモジュール | 作成済み |
| `infra/main.bicepparam` | 環境パラメーター | `chanpay`／Japan East、Free Tier、400 RU/s |

---

## 9. 次の手順

> 現在：既存のFunction Appへのアプリ公開と基本的な接続確認は完了しています。

1. 実際のブラウザーで、イベント作成から口座・決済・給与・銀行操作までの業務フローを検証します。
2. Flex共有メモリクォータ、性能、監視は必要に応じて実環境で別途検証します。
3. Bicepを再デプロイする場合は、事前にwhat-ifの変更候補と未解析箇所を確認します。

---

## 10. 月額料金の概算

2026-12-18にAzure Retail Prices APIで取得したJapan East・円建て小売単価による例です。税・契約割引・為替変更は含めず、実請求額を保証しません。Free Tier、Functionsの無料枠、Log Analytics無料枠が利用可能で、他のアプリによる無料枠消費がないと仮定します。

| サービス | 仮定と計算 | 月額 |
| --- | --- | ---: |
| Cosmos DB | 400 RU/s、データ25 GB以内、Free Tier適用 | 0円 |
| Functions 2アプリ合計 | 2 GBインスタンス、合計1万実行、実行中のインスタンス時間合計1万秒（2万GB秒）、常時使用可能なし。月25万実行・10万GB秒の無料枠内 | 0円 |
| Storage 2アカウント合計 | Hot LRS保存2 GB × 3.1819円、書込1万回 × 7.9547円／万回、読取10万回 × 0.6364円／万回 | 約20.68円 |
| Application Insights／Log Analytics | ログ1 GB、課金アカウントの5 GB無料枠内、保持30日 | 0円 |
| **小計** | 上記の仮定に限る | **約21円／月＋未計上分** |

データ転送、その他のStorage操作・容量、バックアップ、追加ログ、無料枠超過などは別途発生します。ブート・静的ファイルにもFunction実行とStorageアクセスが発生し、実際の実行時間・件数は未測定です。Functions無料枠は対象となる有料従量課金サブスクリプションの全Function Appで共有し、Log Analyticsの無料枠も課金アカウント内で共有します。無料枠超過後の参考単価はFunctionsオンデマンドで0.0041円／GB秒、0.0006円／10実行、Log Analytics取り込み531.3773円／GBです。

Cosmos Free Tierが使えない場合、このテンプレートの既定設定のままでは作成できず、自動的に有料へ切り替わりません。利用者が有料構成を選び直す場合、400 RU/sを730時間使用すると、1.4319円／100 RU/s・時間 × 4 × 730＝約4,181円／月が上記に加算されます。保存容量等も別料金です。実際の資格・単価・契約条件は[Azure料金計算ツール](https://azure.microsoft.com/ja-jp/pricing/calculator/)で確認します。

---

## 参照資料

- [Azure Functions Flex Consumption](https://learn.microsoft.com/en-us/azure/azure-functions/flex-consumption-plan)
- [Azure Functionsの価格](https://azure.microsoft.com/ja-jp/pricing/details/functions/)
- [Azure Retail Prices API](https://learn.microsoft.com/en-us/rest/api/cost-management/retail-prices/azure-retail-prices)
- [Azure Functionsの対応言語](https://learn.microsoft.com/en-us/azure/azure-functions/supported-languages)
- [Azure Functionsのリージョン別.NETランタイム確認方法](https://learn.microsoft.com/en-us/cli/azure/functionapp#az-functionapp-list-flexconsumption-runtimes)
- [Cosmos DB Free Tier](https://learn.microsoft.com/en-us/azure/cosmos-db/free-tier)
- [Cosmos DBのサービスクォータと上限](https://learn.microsoft.com/en-us/azure/cosmos-db/concepts-limits)
- [Azureサブスクリプションのサービス上限](https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/azure-subscription-service-limits)
- [Cosmos DBのトランザクションバッチ](https://learn.microsoft.com/en-us/azure/cosmos-db/transactional-batch)
- `docs/requirements.md`、`docs/design.md`、`docs/detailed-design.md`
az login --scope https://management.core.windows.net//.default