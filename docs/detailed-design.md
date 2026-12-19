# ChanPay 詳細設計書

- 状態：アプリケーション実装済み。`requirements.md` が確定要件、`design.md` が基本設計。本書は現行実装を記録し、要件の未承認提案・技術上の未検証事項を区別する。
- 対象：Blazor WebAssembly、.NET 11 isolated Functions API／静的ホスト、Cosmos DB永続化、テスト、Bicep。Azureリソース作成・デプロイは未実施。
- 実装上の方式：operation記録は業務更新と同じTransactional Batchで確定し、処理中のpending文書・leaseは作成しない（6.4節）。操作照会APIは主体と操作キーで結果を取得し、給与振込先の氏名確認用APIを提供する。履歴と元取引の対応付けは実装済みだが、要件上の承認状態は別途扱う。
- 技術検証・未決事項は10節。ローカルビルド・テスト・HTTP確認とAzure実環境／Cosmos統合検証を区別する。

## 1. 構成と責務

| 単位 | 責務 | 状態 |
| --- | --- | --- |
| `ChanPay.Web` | Blazor WebAssemblyの店舗・銀行・Kiosk画面、API呼出、カメラ・音声・PDF表示 | 実装済み。実機確認は未実施 |
| `ChanPay.StaticHost` | Web発行物をFunctions HTTPトリガーで配信 | 実装済み。ローカルHTTP確認済み |
| `ChanPay.Api` | .NET 11 isolated Functions HTTP API、認証・権限とアプリケーションサービスの接続 | 実装済み。ローカルCosmos接続は未確認 |
| `ChanPay.Application` / `ChanPay.Domain` | 業務ユースケースとドメイン規則 | 実装済み。単体・インメモリ結合テストあり |
| `ChanPay.Persistence` | Cosmos文書、シリアライザー、Transactional Batch、検索・ページング | 実装済み。実Cosmos統合テストは未実施 |
| `ChanPay.Cards` | 個人口座カードPDFとQR生成 | 実装済み。ブラウザー実機印刷は未確認 |
| `tests/*` | Domain、Application、Cards、Persistence、API、Web、StaticHostのテスト | 実装済み |
| Bicep／Azure | Functions、Storage、Cosmos、監視、ID等のインフラ | Bicep作成済み、未デプロイ |

Functions v4、.NET 11 isolatedを使用し、APIと静的配信は別Function Appとして構成する。StaticHostは発行済みWeb成果物をビルド／発行出力へ取り込む。HTTP DTO、業務状態、永続化モデルを分離し、CosmosClientはプロセス内で再利用する。ブラウザーにFunctionキーやCosmos認証情報を配布しない。

## 2. 共通規約

### 2.1 入力と表示

| 項目 | 詳細設計案 |
| --- | --- |
| イベントコード・名前 | 入力前後の空白を除去しUnicode NFCに正規化。大文字・小文字を区別。正規化後の値を登録・照合し、表示値としても使用。空文字・制御文字を拒否。文字数制約はQRの印刷検証と容量測定後に決定し、追加制約はユーザーに明示する |
| 口座番号 | JSON・画面とも `"101"`～`"999"` の3桁文字列。サーバーは範囲と形式を検査。カウンターのみ整数101～1000 |
| 金額・残高 | APIとDBはASCIIの正規化10進整数文字列。入力金額は `^[1-9][0-9]*$`、残高は `0` または同形式。クライアントでも文字列として扱い、サーバーで任意精度整数を使う。0、符号、小数、空白、先頭ゼロ、指数表記を拒否。桁区切りは表示のみ。基盤容量を超えた場合は明示エラーであり、業務限度額ではない |
| 日時 | DBとAPIはUTC ISO 8601、画面は端末のローカル時刻を表示。日時と取引IDで順序を安定化 |
| ID | eventId・transactionIdはランダムUUID、操作キーはクライアント発行UUID。セッションは十分な乱数の不透明な値。IDの一致だけでアクセスを許可しない |
| エラー表示 | フィールド単位で日本語表示し、入力を保持。エラーを色だけで表さない。送信中・成功・拒否・結果不明を区別 |

`admin` と同名の口座は一律禁止しない。ログイン要求に `admin` と `account` のモードを設け、adminモードは `admin` のみ、accountモードはイベントコード＋名前を使う。Kioskではaccountモードのみ。これは利用者に追加の認証情報を求めない画面上の区別。

### 2.2 表示とアクセシビリティ

日本語、赤を基調とするFluent UI準拠の表示。タップ領域、文字の拡大、キーボード・読み上げ、コントラストを実機で確認する。金額は「100 ポイント」のように単位を添え、支払元・相手・金額のラベルを省略しない。店舗は縦長、銀行は横長、KioskはiPadで表示する。画面幅が狭い場合は項目を縦に並べる。Fluent UI Blazorは候補であり未採用・未選定バージョン。

## 3. 画面詳細

全画面で読み込み中・エラー・空状態を表示し、イベントを切り替えると前の選択・検索条件を消す。残高はホームへ戻った時と取引確定後に再取得する。画面上の表示残高を決済の可否判定の根拠にせず、サーバーで再検証する。

| ID・画面 | 入力・表示 | 操作と遷移 |
| --- | --- | --- |
| S01 入口 | 店舗／銀行／Kiosk | 選択後に対応ログインへ |
| S02 店舗ログイン | イベントコード、屋号 | 識別し法人ならS03。それ以外は理由を表示 |
| S03 店舗ホーム | 屋号、番号、残高 | 決済S04、給与S05、履歴S06、利用終了 |
| S04 決済 | カメラ、識別した個人の名前・番号、金額 | 読取→相手照会→金額入力→支払元の個人名・番号・金額を大きく確認→「決済」→送信中→確定画面・音声。QR不正、別イベント、金額不正、残高不足を表示。確認内容を変更したら再確認 |
| S05 給与 | 振込先の個人口座番号、金額、確認した相手名 | 相手照会→支払元の屋号・番号・金額と振込先を確認→「振り込む」→結果。従業員登録不要 |
| S06 店舗履歴 | 日時、種類、金額、相手名・番号（相手がある場合） | 新しい順、追加読込、店舗ホームへ |
| S07 銀行ログイン | adminモードの `admin`、またはイベントコード・個人名 | 銀行権限を確認しS08。権限なしは拒否 |
| S08 銀行ホーム | イベント名／コード、口座検索、銀行操作 | adminはS09でイベント選択・作成。従業員は所属イベント固定。S10～S12へ |
| S09 イベント | イベントコード手入力、一覧 | adminのみ作成・選択。重複コードは拒否 |
| S10 口座開設・検索 | 種別、名前、個人の銀行権限、口座一覧 | 開設確認→確定。個人はPDF表示を開始、法人は番号を表示。同名・枯渇時は拒否。検索結果からS11・S12 |
| S11 口座詳細 | 名前、番号、残高、取引履歴、個人の銀行権限 | 預入／払戻は金額・口座を確認し確定。個人のみ権限切替・カード再発行。名前変更なし |
| S12 取消 | イベント内履歴、元取引の日時・種類・金額・両口座 | 決済・給与を選択し確認。「受取側が不足しても支払元に全額戻る」と説明→取消。対象外・取消済みは理由を表示 |
| S13 Kiosk | QR読取またはイベントコード＋ニックネーム | 個人識別→残高・全履歴。利用終了で画面・セッション・カメラを消去しS01へ |

取引結果が不明な画面では「結果を確認しています。新しく操作しないでください」と表示し、同じ操作の照会と安全な再送だけを提供する。終了を選んだ場合は未確定である旨を警告する。未確定情報の保持と消去は6.5節。

### 3.1 カードとブラウザー連携

- QRの候補形式：UTF-8 JSON `{"v":1,"eventCode":"イベントコード","nickname":"ニックネーム"}`。URLではなくデータ。必須フィールドとバージョンを検査し、読み取った値を手入力と同じ正規化・識別処理に渡す。データ量・文字種を変えた印刷物で読取を検証する。
- カードPDF：1ページに番号・ニックネーム・QRを大きく配置。日本語フォントの埋め込み、余白とQR静穏領域、印刷倍率、著作権とフォント／ライブラリのライセンスを確認。QR寸法は対応端末・印刷条件で決定する。再発行は同じ情報であり旧カードを無効化しない。
- カメラ：HTTPSかつユーザー操作後に起動。成功・拒否・中断・画面離脱時はトラックを停止。Kioskは手入力も可能。不正QRや権限拒否は再試行可能にする。
- PDF：認証付きfetchでBlobを取得してブラウザーで表示。ユーザー操作とポップアップ制限の関係、iPadの表示・印刷をPoCで検証する。開設が成功しPDFのみ失敗した場合、口座は成功と表示して再発行を案内し、開設APIを新規キーで再送しない。
- 決済音：「チャンペイ！」の音声を事前準備し、サーバーの成功確定後に再生。失敗時も決済を戻さず、表示と再生操作を提供。非同期成功後に要件どおり自動再生できるか実機検証する。

## 4. API詳細

### 4.1 共通

ルート `/api/v1`、UTF-8 JSON、金額と番号は2.1節の文字列。ログイン以外は `Authorization: Bearer <session>`、業務更新は `Idempotency-Key: <UUID>`。PDFのみ `application/pdf`。各APIでセッションの期限と主体を検査し、イベント指定をセッションと照合する。ログインはFunction認証Anonymous、業務APIもFunctionキーを使わないがアプリ内のセッション・権限検証は必須。CORSの許可元はフロントのHTTPSオリジンに限定し、`Authorization`、`Content-Type`、`Idempotency-Key`、継続トークン用ヘッダーを許可する。

共通エラーは `{"error":{"code":"INSUFFICIENT_FUNDS","message":"残高が足りません。","field":null,"requestId":"..."}}`。入力不備400、未認証・期限切れ401、権限外403、対象なし404、業務競合409、基盤上の要求サイズ超過413、制限429、サーバー障害5xx。コードは `INVALID_INPUT`、`NOT_AUTHENTICATED`、`FORBIDDEN`、`NOT_FOUND`、`EVENT_MISMATCH`、`DUPLICATE_NAME`、`DUPLICATE_EVENT`、`ACCOUNT_NUMBERS_EXHAUSTED`、`INSUFFICIENT_FUNDS`、`REVERSAL_NOT_ALLOWED`、`ALREADY_REVERSED`、`IDEMPOTENCY_CONFLICT`、`REQUEST_TOO_LARGE`、`TEMPORARY_FAILURE` を使用。認証や入力検証に失敗した要求は業務更新を行わない。5xx・通信断・タイムアウトは結果不明として扱う。エラー応答・ログに入力された名前、コード、QR、トークン、操作キーを含めない。

`{event}` はランダムeventId、`{number}` は3桁番号。口座の存在を確認してもイベントが違う場合は業務データを返さない。銀行従業員が別イベントを指定すれば403。店舗が別イベントのQRを読んだ場合は `EVENT_MISMATCH` とし残高を変更しない。

### 4.2 識別・イベント・口座

以下の要求・応答のフィールドは必須。`null` 許容を明示したもの以外の未指定・未知フィールドは400。成功時レスポンスは認証情報を除き型と値を保存可能。

| Method・パス | 主体 | 要求 → 成功応答 |
| --- | --- | --- |
| POST `/sessions` | 未認証 | admin `{"mode":"admin","name":"admin"}` または口座 `{"mode":"account","eventCode":"...","name":"..."}` → 200 `{sessionToken,expiresAt,principal:{kind,number,eventId,bankRole}}`。adminのnumber・eventIdはnull。入口ごとの種別・権限検査はログイン後のAPIでも実施 |
| DELETE `/sessions/current` | 本人 | 本文なし → 204。サーバーで無効化し、クライアントは成功・失敗にかかわらずローカル状態を消す |
| POST `/events` | admin | `{code}` → 201 `{eventId,code}`。コード重複は409 |
| GET `/events` | admin | 本文なし → 200 `{items:[{eventId,code}],nextCursor}` |
| POST `/events/{event}/accounts` | 当該イベント銀行 | `{kind:"person"または"business",name,bankRole}` → 201 `{number,eventId,kind,name,balance,bankRole}`。法人のbankRoleはfalseのみ。初期値はperson `"3000"`、business `"0"` |
| GET `/events/{event}/accounts` | 当該イベント銀行 | 条件なし一覧 → 200 `{items:[account],nextCursor}`。検索は別のPOSTを使う |
| GET `/events/{event}/accounts/{number}` | 銀行またはその口座本人 | 本文なし → 200 `{number,eventId,kind,name,balance}`。銀行向け応答には `bankRole` も含める |
| PATCH `/events/{event}/accounts/{number}/bank-role` | 当該イベント銀行 | `{enabled:trueまたはfalse}` → 200 `{number,bankRole}`。対象は個人のみ。自分の解除も可能、以降の銀行操作は拒否 |
| GET `/events/{event}/accounts/{number}/card` | adminまたは当該イベント銀行 | 本文なし → 200 PDF。個人口座のみ |

口座検索は `GET` の本文を利用しない。具体的には `POST /events/{event}/account-search` に `{number:nullまたは3桁,name:nullまたは文字列,cursor:nullまたは文字列}` を渡し、上記GET一覧は検索条件なしの一覧として使う。検索は副作用がないため冪等キー不要。nameの一致方式は正規化後の完全一致。本人・店舗に銀行向け検索は公開しない。

### 4.3 取引・履歴・操作

| Method・パス | 主体 | 要求 → 成功応答 |
| --- | --- | --- |
| POST `/events/{event}/payment-target` | 店舗 | `{eventCode,nickname}` → 200 `{number,name}`。個人かつ同一イベントを検証 |
| GET `/events/{event}/salary-target/{number}` | 店舗 | 本文なし → 200 `{number,name}`。同一イベントの個人のみ、残高や銀行権限は返さない |
| POST `/events/{event}/payments` | 店舗 | `{eventCode,nickname,amount}` → 201 `{transactionId,amount,source:{number,name},destination:{number,name}}`。確定時にQR由来の識別情報を再検証し、店舗を受取先とする |
| POST `/events/{event}/salaries` | 店舗 | `{destinationNumber,amount}` → 201 同じ取引結果形式。店舗を支払元とする |
| POST `/events/{event}/cash-operations` | 銀行 | `{number,kind:"deposit"または"withdrawal",amount}` → 201 `{transactionId,number,kind,amount,balance}` |
| POST `/events/{event}/transactions/{id}/reversal` | 銀行 | 空オブジェクト `{}` → 201 `{transactionId,originalTransactionId,amount}`。amountは元の支払側への返還全額 |
| GET `/events/{event}/transactions` | 銀行 | → 200 `{items:[transaction],nextCursor}`。イベント内のみ、取消対象選択に利用 |
| GET `/events/{event}/accounts/{number}/transactions` | 銀行または本人 | → 200 `{items:[transaction],nextCursor}`。該当口座の全種類 |
| GET `/operations/current` | 元の操作主体 | `Idempotency-Key` ヘッダーで照会 → 200 `{state:"succeeded"または"rejected",httpStatus,result}`。operationが見つからなければ404 `OPERATION_NOT_FOUND`。応答不明時の404は未実行の証明ではなく、pending状態や202は返さない |

`transaction` 応答は `{id,kind,occurredAt,amount,source,destination,reversed,originalTransactionId}`。相手のない取引は該当するsourceまたはdestinationをnullとし、相手がある場合は `{number,name}`。`reversed` は決済・給与の取消状態、その他はfalse。`originalTransactionId` は取消以外null。初期付与は個人 `opening`・金額 `"3000"`、法人は `opening`・金額 `"0"` として記録する。履歴には金額と相手を表示し、取消の金額は受取側からの実際の減額ではなく返還全額とする。

一覧は `{items,nextCursor}`、続きがなければ `nextCursor:null`。ページサイズは初期20・最大100の設計値。`Continuation-Token` ヘッダーを次の要求に渡す。検索条件・イベント・主体にカーソルを束縛し、異なる条件で使えば400。Cosmos継続トークンを主体・条件とともに改ざん検出可能な不透明トークンで包む方式を採用候補とし、署名鍵の管理・SDKのトークンサイズを実装前に検証する。検索POSTではヘッダーではなく本文のcursorを使用する。トークンはログに出さない。取得中に発生した新規取引は次回先頭更新で取得し、履歴がスナップショットになるとは保証しない。

### 4.4 認証と権限

- セッションは256ビットの乱数を生成し、サーバーにハッシュを保持。発行から8時間の暫定固定期限を各要求で検証し、TTLの削除タイミングには依存しない。`sessionStorage` に保持しBearerヘッダーで送る。期限切れは再識別。adminと口座の主体IDはセッションが変わっても不変。
- 毎回主体とイベントを照合し、銀行操作では最新の個人口座のbankRoleを読み取る。更新時は後述の条件付き書換えを同一バッチに含める。権限解除後の新規銀行要求と銀行操作の結果照会は拒否し、必要ならadminが履歴を確認する。店舗・Kioskは自口座の照会のみ。イベント作成・一覧はadminのみ。
- 認証の仕組みは、イベントコードと名前を知っていれば誰でもなりすませる。トイアプリの要件を反映したものであり、実際のお金や公開サービスには使えない。

## 5. Cosmos DB文書・検索

### 5.1 コンテナー

単一DB・単一コンテナー、パーティションキー `/partition`、全項目 `partition:"app"` を現行実装で使用する。これは`requirements.md` TECH-06が候補として挙げるイベントコードpartitionとは異なり、要件として承認された変更ではない。全イベント共通採番とイベント内業務更新を同一Transactional Batchにするための実装上の選択だが、単一論理パーティションの容量・処理能力、イベント隔離、代替データ設計との比較は未検証であり、Azure構築前に要件・設計の整合を確定する。単一書込みリージョン、Strong整合性も実環境では未検証。20 GB／論理パーティションが上限となる。40口座は性能目安でありアプリの制限値ではない。1000 RU/s・25 GBはFree Tier全体の無料枠であり、単一論理パーティションの20 GBとは異なる。operation・transaction・採番・claimはTTLで消さない。コンテナーの `defaultTtl:-1` を設定し、sessionのみに `ttl` 秒を設定する。TTLによる消去は後処理であり、認証時はexpiresAtを明示比較する。

### 5.2 文書定義

全件に `id`、`type`、`partition`、`schemaVersion:1`。`_etag` はCosmos側のシステム属性であり保存要求から再利用しない。各IDは型プレフィックスで名前空間を分ける。

| type | `id` と必須属性 | 制約・用途 |
| --- | --- | --- |
| event | `event:<hash>`、eventId、code、createdAt | hashは型タグと長さを付けた正規化コードのSHA-256を16進表現。eventIdは別途生成UUID。一意性とコードからの参照を両立。eventId検索はクエリで実施 |
| counter | `counter:account`、nextAccountNumber | 101から開始。1000は枯渇。初期化はid固定Create、409なら既存を利用 |
| nameClaim | `name:<hash>`、eventId、normalizedName、number | hashは型タグ付き長さプレフィックス付きUTF-8のeventId・名前から算出。個人・法人共通の重複防止 |
| account | `account:<number>`、eventId、number、kind、name、balance、bankRole、createdAt | 番号は全イベント共通。kindはperson/business。bankRoleは法人false。残高は非負。名前は不変 |
| transaction | `transaction:<uuid>`、eventId、transactionId、kind、occurredAt、amount、accountNumbers、source、destination、changes、reversed、originalTransactionId | 1取引1文書。changesは口座番号ごとの符号付き増減を内部記録。reversedは元の決済・給与だけ更新。名前は取引時点のスナップショット |
| operation | `operation:<hash>`、actorId、requestHash、decisionType、decisionJson、state、access、httpStatus、resultJson、createdAt、updatedAt | 実装では確定済みの成功／拒否結果のみを業務変更と同一バッチでCreateする。pending、ownerId、leaseUntilは持たない。hashは主体ID・操作キーから決定し、TTLで削除しない |
| session | `session:<hash>`、actorId、eventId、expiresAt、ttl | 生のセッション値は保存しない。adminのeventIdはnull |

nullable：transactionのsource・destination・originalTransactionId、operationとsessionのeventId。`createdAt` 等はUTC文字列。counter、operation、session、グローバルadminはeventIdを必須にしない。異なる入力の連結衝突を防ぐため、決定的hashは対象型の固定タグと各UTF-8値のバイト長を含む。event・nameClaimのハッシュ一致時は保存した正規化済み文字列も比較し、不一致なら明示的な内部エラーとする。セッション・操作キーの生値は保存しない。

### 5.3 履歴とクエリ

- 履歴は `type=transaction AND eventId=@event AND ARRAY_CONTAINS(accountNumbers,@number)`。イベント全体はnumber条件なし。`occurredAt DESC, transactionId DESC`、継続トークンで取得。`opening`・deposit・withdrawal・payment・salary・reversalをすべて含める。銀行は一覧から元取引の取消状態を確認できる。
- 口座一覧は `type=account AND eventId=@event`、番号または正規化名による絞り込み。イベント一覧はadminのみ。検索条件はすべてパラメーター化する。
- まずCosmosの標準インデックスを使い、2項目ORDER BYに必要な複合インデックスを構成する。実クエリでARRAY_CONTAINS・複合インデックス・継続トークン・RUを検証する。異なるページ間の挿入・元取引の取消状態更新を許し、固定スナップショットではないことを前提にする。

## 6. 処理詳細と整合性

すべての業務更新は認証→入力正規化→操作結果の事前照会→最新データ取得→業務検証→口座・履歴・確定operationを同一パーティションのTransactional Batchで更新→応答、の順。処理中のoperation状態は保存せず、確定した成功／拒否結果のみ記録する。バッチは最大100操作・2 MB・実行5秒という基盤制約の範囲であることを測定する。テスト不能なほど大きい要求は明示的に拒否し、成功としない。

### 6.1 イベント・口座

1. イベント作成：admin検証後、正規化コードからevent文書IDを導出。eventIdを生成し、eventと確定operationを同じバッチでCreateする。event ID競合は保存値と比較して重複を返す。
2. 口座開設：銀行権限とイベント、種別・名前を確認。counterを読み番号が1000以上なら拒否。counterをETag付きで次番号へ置換し、nameClaim・account・opening transaction・確定operationを同一バッチでCreate／更新する。銀行従業員が実行する場合は実行者accountの権限をETag付き条件置換で検証。
3. person残高3000、business残高0。成功順に101から999まで欠番なく付与し、再利用しない。ETag競合時は最新状態を読み直して再検証。nameClaim競合なら重複拒否。開設成功とPDF生成は別処理。
4. 権限変更：対象がpersonか検証し、対象のbankRoleをETag付き更新。実行者と対象が同一なら一つのETag付き置換にまとめる。確定operationを同一バッチでCreateする。複数回設定は個別の操作として記録し、状態が同じでも更新自体は成功してよい。

### 6.2 決済・給与・入出金

- 決済：入力コードと個人名でpersonを再識別し、ログイン済みbusinessと同イベントか確認。個人を支払元、法人を受取先とする。給与：入力番号を読み、同イベントのpersonを受取先、businessを支払元とする。A>0、送金元残高>=Aを検証し、両口座をETag付き置換、transactionと確定operationをCreateする。
- 預入：口座残高にA加算。払戻：残高>=Aを確認しA減算。対象accountをETag付きで置換し、transactionと確定operationをCreateする。必要な実行者権限検証も同じバッチに含める。
- 銀行実行者が預入・払戻対象と同じ個人口座なら、残高変更と権限検証を1回のETag付き置換に統合する。取消対象のどちらかと実行者が同一の場合も同様。異なる対象は実行者の変更なし条件付き置換を含める。各バッチで同じaccountを2回置換しない。
- 実行者口座の変更なし置換も競合・RUを発生させる。ETagが変われば業務状態と権限を再取得・再検証。未確定な応答の後は同じ操作キーで確認する。

### 6.3 取消

1. 元transactionを読み、イベント一致、kindがpayment/salary、未取消を確認する。支払元・受取先・金額Aを元記録から導出し、クライアントの指定値を信用しない。
2. 元受取先の現在残高Bを読み `debit=min(A,B)` を減算、元支払元にはAを加算する。元受取先は負にならない。不足分 `A-debit` だけ全口座の残高合計は増える。
3. 両accountをETag付き置換、元transactionを `reversed=true` にETag付き置換、reversal transactionと確定operationをCreateする。銀行従業員の権限チェックも同一バッチ。実行者が片方の口座なら変更を統合する。
4. 取消履歴のamountはA。内部changesは元受取先 `-debit` と元支払元 `+A`。元transaction IDとの対応付けは未承認提案に基づく。預入・払戻・opening・reversal、および取消済みの再取消は拒否。2要求が競合した場合は元transactionのETagにより片方だけ確定する。

### 6.4 冪等性と並行要求

operation IDは主体IDと操作キーから決定し、要求ハッシュは操作種別、主体ID、イベントID、正規化済み業務フィールドから決定する。要求ハッシュ自体に操作キーは含めず、セッションID・JSONプロパティ順序・空白にも依存しない。同じ主体・同じ操作キーの並行要求を含め、operation文書は業務変更と同じTransactional Batch内で作成する。事前pending確保やleaseは実装しない。

1. 新規要求は最新状態を読み、業務検証後、口座・取引履歴・確定operationを同一パーティションのBatchでCreate／更新する。業務拒否は拒否結果をoperationとして保存し、次回同一キー・同一要求に同じ拒否結果を返す。
2. 同じキーの要求が競合した場合、勝者のBatchだけが確定する。競合側はoperationを再取得し、同じ要求ハッシュなら保存済み結果を返す。ハッシュが異なる同一キーの再利用は409とする。operation作成と業務変更が一体なので、取引だけ成立して結果記録が欠落することを避ける。
3. Cosmos応答が不明な場合、結果照会の404は未実行の証明ではない。クライアントは同じキー・同一内容を保持して再照会／再送し、後から確定したBatchの結果を得る。新しいキーで同じ意図を自動再送しない。APIはpending状態や202を返さない。
4. Create・置換・バッチの409、412、429や5xxではoperationと業務状態を再取得する。ETag競合時は権限・残高を再検証し、429はRetry-Afterに従って有限回再試行する。バッチ内424は原因となった失敗操作と区別する。確定結果が読めない場合は成功扱いせず、結果不明の非2xxを返す。
5. operationはTTLで削除しない。CosmosのETag・Transactional Batchにおけるこの方式の競合、タイムアウト、再試行動作は実DBの統合試験が未実施であり、検証が必要。

### 6.5 クライアント状態

確認時に操作キーを発行し、正規化前の再送用要求・送信先・主体をsessionStorageに保存してから送信する。確認内容変更時は送信前なら新キー。応答が不明なら同一キー・同一内容で照会／再送し、元の主体で再ログインして継続できる。ブラウザーに保存できない場合は送信前に明示エラーにして二重計上を避ける。確定後は情報を消去。意図した終了時に未確定なら警告し、終了時には消す。タブ終了等で消えた場合は新規キーで同じ意図を自動再送せず、履歴等を確認し結果不明として扱う。Kioskは更新しないため終了時にすべて消す。複数端末で別キーが発行された同じ意図の操作は自動識別できない。

## 7. 静的配信・Bicep詳細

### 7.1 静的配信

フロントFunctionsのルートプレフィックスは空。`/` と登録済み画面ルートはindex.html、公開資産はビルド時の相対パス許可リストで配信し、それ以外は404。`_framework`等の欠落ファイルはHTMLにフォールバックしない。正規化前後のパスを検査しトラバーサルを拒否。各種MIME、UTF-8、バイナリ応答、圧縮済み資産、`Vary: Accept-Encoding`、フィンガープリント資産とHTML別のキャッシュ方針をPoCで確認する。配信ホストへのユーザーデータ・認証情報の保存は行わない。

### 7.2 リソースと設定

| Bicep単位 | 生成・設定 | 入出力・依存 |
| --- | --- | --- |
| main | 環境パラメーターを検証し各モジュールを接続 | 環境名、リージョン、CORSオリジン、Cosmosスループット、リソース名。出力は非秘密のURL・IDのみ |
| identity | フロント・API用のユーザー割当マネージドID | principalId・clientId・resourceIdを後続に渡す |
| storage | Functionsホスト用Storage、両Appに分けたデプロイコンテナー | HTTPS、TLS、Blob等の必要権限。共有の可否を検証 |
| cosmos | NoSQL account、DB、container、データプレーンロール | Free Tier有効、provisioned、単一書込み、Strong案、partition・TTL・索引。API IDに必要なデータ権限のみ |
| monitoring | Workspace、Application Insights | 接続設定をAppに渡す。保持・課金は環境別に設定 |
| functions | FC1 Linux planとFunction Appをフロント・API別に作成 | Functions v4、.NET 11 isolated、HTTPS、deployment storage認証、ホストStorage接続、API CORS・Cosmos endpoint |

- Flexは `functionAppConfig` のruntime、deployment.storage、scaleAndConcurrencyで設定する。フロント・APIのホストストレージ設定とパッケージBlob接続は別物としてそれぞれ設定。IDの指定方法とBlob／Queue／Tableの必要権限をFunctions公式資料・実際のトリガー構成で確定する。権限伝播を考慮し、ID・ロール付与後の起動を検証する。
- CosmosのFree Tierは1サブスクリプションにつき1アカウント。既存の有無を事前確認し、無い場合に新規作成する。手動スループット1000 RU/sを初期候補としRU・コストを検証。既存Free Tierを利用する場合の所有権・DB作成権限も確認。Functions・Storage・監視の費用は無料保証されない。
- BicepのAPIバージョンは対象リージョン・スキーマで固定。子リソースにparentを使用、型付きパラメーターを使い、secretや接続文字列を出力しない。必要に応じAVM採用を検討。サイト設定の具体値やRBACの過不足はテンプレート作成・実機PoC時に検証。
- 監視ではHTTP件数・時間・状態、依存先429・412、RU、論理パーティション容量を測定。イベントコード、名前、QR、セッション、操作キー、要求・応答本文を記録しない。URLや自動依存先ログへの値の混入を確認。アプリケーション例外は相関IDと種別を記録し、秘密・個人データは除外する。

## 8. コンポーネント・実装境界

| コンポーネント | 入力 → 出力・責務 |
| --- | --- |
| `SessionService` | 識別情報 → セッション。期限・主体・イベントとbankRoleの検証 |
| `AccountService` | 開設・照会・権限変更。連番・同名・初期付与の整合性 |
| `TransferService` | 決済・給与・入出金。BigIntegerの正整数・残高・イベント・種類を検証 |
| `ReversalService` | 元取引ID → 全額返還・不足吸収・重複防止 |
| `OperationQueryService` / 永続化ストア | 主体・キー → 保存済み確定結果の照会と、Transactional Batchによる業務結果との一体確定 |
| `HistoryQueryService` | 主体・イベント・口座・cursor → 認可済みページ |
| `CardService` | 個人情報 → PDF。QR生成・フォント・レイアウト |
| `BrowserInterop` | カメラ・音声・Blob表示。失敗を画面へ返し後片付け |

サービス名は実装案。業務規則をHTTPハンドラーや画面で重複させず、Cosmosの操作結果とドメインの拒否を区別する。計算・検証は純粋な処理として単体試験可能にし、ETag・バッチ・権限競合はCosmos統合試験で検証する。

## 9. 試験設計

| ID | 検証手順・期待結果 |
| --- | --- |
| T01 | イベントを混在させ法人・個人を同時開設。101から重複なし。41件目成功。999の次は全イベントで拒否し採番も履歴も変えない |
| T02 | 同じイベントで個人名と屋号を同時登録。一方だけ成功。同名を別イベントでは登録可能。NFC・前後空白・大小文字の設計どおりの扱いを検証 |
| T03 | 個人3000・法人0のopening履歴と口座を確認。PDF失敗でも成功した口座は1つ、再発行できる |
| T04 | admin・銀行権限あり／なし・法人・個人で各APIを操作。イベント外の読み書き、個人以外の権限設定、非adminのイベント作成を拒否 |
| T05 | 銀行権限解除と銀行更新を並行実行。バッチ確定順に整合し、解除後の権限なし更新は成立しない。実行者自身への入出金・自身の権限変更・自身を含む給与取消でも正しく更新 |
| T06 | 決済・給与・払戻で0、負数、小数、不正文字、残高超過を拒否。残高と同額・1ポイント・大きい整数は受理し、変更と履歴が一体 |
| T07 | 100ポイントの決済と給与をそれぞれ取消。元受取残高0／30／100／150で減額0／30／100／100、支払元加算100、履歴100。残高合計の増分は100／70／0／0 |
| T08 | 預入・払戻・opening・取消の取消と重複取消を拒否し、残高・履歴を変えない。同じ元取引への異なるキーの同時取消は1件だけ成功し、他は拒否 |
| T09 | 同一キーの同時要求、違う内容、応答喪失、結果照会404後の同一キー再送を検証。同一キーの成功・拒否は1つに確定し、別内容は409。新キーによる自動再送はしない |
| T10 | Batchの確定前・確定後のタイムアウト、競合、プロセス停止後の同一キー再送を実Cosmosで検証。口座・履歴・確定operationが一体で更新され、確定後の再送は同じ結果となる |
| T11 | 同じ残高を使う異なるキーの同時決済。412で再検証し残高負数・履歴欠落なし。バッチ内409／412／424・429とタイムアウトを注入 |
| T12 | 印刷したQRをスマホ・iPadで読取。Kiosk手入力と同一口座、別イベントQRは決済拒否。利用終了後に履歴・認証情報・映像が残らない |
| T13 | 個人・法人の全種類の履歴を複数ページで確認。取消との対応と相手名・金額が正しい。ページング中の挿入や取消状態更新を検証 |
| T14 | 主要ブラウザー実機でPDF表示・印刷、カメラ、決済音、拒否・失敗表示を確認。1Mbps・40口座相当で初回・再訪・API・コールドスタートを計測し、5秒は目安として記録 |
| T15 | Bicep build・lint・what-if、権限・Free Tier・CORS・Storage接続・Cosmos TTL・監視を検証。デプロイは別途依頼後 |

AC-01～17の対応：01=T01、02=T02/T03、03=T03/T12/T14、04=T04/T05、05=T04/T12、06=T06/T12/T14、07=T06/T13、08=T12/T13、09=T05/T06/T13、10=T07/T08、11=T06、12=T09～T11、13=T14、14=T04、15=T12、16=T08、17=T01。TECH-01～07は1・5・7節。T01～T15は目標試験一覧であり、実装済みの自動テストと未実施のCosmos実統合・実機試験は10節で区別する。

## 10. 実装前の検証・未決

| 項目 | 現状と通過条件 |
| --- | --- |
| Functions配信 | Core Tools 4.6.0のローカル起動で `/` と `/bank` が200、未知ルートと欠落framework資産が404、Brotli応答が200でContent-Encoding/Varyを確認。SPAのno-cacheとq=0圧縮選択は単体テスト追加済み。Flex上・1Mbpsでの実証は未実施 |
| .NET 11／Functions | `Azure.Functions.Sdk` 1.0.1、Worker 2.52.0、HTTP ASP.NET Core integration 2.1.1でローカルビルド・Core Tools起動を確認。Japan EastのFlexランタイム一覧に.NET 11 isolatedは存在するが、Azure上のHTTP実行と監視は未確認 |
| 音声・PDF・QR | PDF／QR生成と模擬試験はあるが、Safari／Chrome／Edge、iPad・スマホでの音声、印刷、実カード読取、日本語フォントは未実証 |
| Cosmos | Cosmos実DB／EmulatorによるTransactional Batch、ETag、競合、曖昧応答、クエリ・継続トークン、RU試験は未実施。現行`partition="app"`とTECH-06候補の整合、容量・費用をAzure作成前に確定する |
| 入力・サイズ | イベントコード／名前の受入範囲、QR寸法、Batch 2 MB制約に収まる技術上限と明示エラーを測定。業務上限と混同しない |
| 方式差分の合意 | 結果照会API、給与相手確認API、元取引との取消対応付けは実装済み。要件との意味上の整合は確認済みだが、未承認提案が含まれる場合は承認を得る |
| ライブラリ | Fluent UI Blazorの採用有無、QR／PDF／フォント／音声関連ライブラリのライセンス・更新方針を確認 |
| インフラ | Bicep作成済み。コンパイル・スナップショット・Azure静的検証は成功。プロバイダー検証とwhat-ifはMFA未認証で中断。Free Tier資格、Flex実クォータ、managed identity・CORS・Storage接続の実環境検証は未実施。詳細と費用概算は`.azure/plan.md`参照 |

## 11. 参照

- [Functions対応言語](https://learn.microsoft.com/en-us/azure/azure-functions/supported-languages)、[.NET isolated](https://learn.microsoft.com/en-us/azure/azure-functions/dotnet-isolated-process-guide)、[Flex Consumption](https://learn.microsoft.com/en-us/azure/azure-functions/flex-consumption-plan)
- [Cosmos DB transactional batch](https://learn.microsoft.com/en-us/azure/cosmos-db/transactional-batch)、[楽観的同時実行制御](https://learn.microsoft.com/en-us/azure/cosmos-db/nosql/database-transactions-optimistic-concurrency)、[TTL](https://learn.microsoft.com/en-us/azure/cosmos-db/time-to-live)、[Free Tier](https://learn.microsoft.com/en-us/azure/cosmos-db/free-tier)
- [Functions接続](https://learn.microsoft.com/en-us/azure/azure-functions/manage-connections)、[Bicep](https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/overview)
- 参照したツール：Azure Functionsベストプラクティス、Cosmos DB Skill、Microsoft Learn、Bicepベストプラクティスとリソーススキーマ。アプリケーションコード・Bicepテンプレートは作成済み。Azureリソースは未作成。
