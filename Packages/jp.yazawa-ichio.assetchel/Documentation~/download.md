# ダウンロード

手元に無いバンドルと生データは、取得元からダウンロードしてから読み込みます。読み込みの経路は1つなので、利用側のコードで、ファイルが手元にあるかどうかによって処理を分ける必要はありません。

## 取得元

- ファイルは`<RemoteBaseUrl>/<ファイル名>`からダウンロードします。後から追加するパッケージは、`AssetPackageSource.RemoteBaseUrl`で別の取得元を指定できます。
- ダウンロードしたファイルは`CacheRoot`に保存します。ダウンロード中は`<ファイル名>.part`に書き込み、サイズが目録と一致したら正しい名前に変更します。`RemoteBaseUrl`か`CacheRoot`が無い場合は、ダウンロードできません。
- ファイルが手元にあるかどうかは、初期化（とパッケージの追加）のときに、`CacheRoot`と同梱フォルダーを1回列挙して判断します。読み込みのたびにファイルの有無を調べることはしません。
- 同梱フォルダーにあるファイルは、最初から手元にあるものとして扱います。

配信サーバーには、ビルドの出力の中身（または`ChangedFiles`のファイル）をそのまま配置します（[目録の形式](catalog-format.md)）。

### 読み込みの途中でダウンロードしない

調整値の`DownloadOnLoad`をOFFにするか、`AssetLoadOptions.DownloadOnLoad`を`Deny`にすると、ファイルが手元に無い場合は通信せず、`AssetNotDownloadedException`で失敗します。例外の`Bundles`には手元に無かったバンドルが、`Bytes`にはその合計サイズが入ります。これは、ダウンロード画面ですべてのファイルをダウンロードしてからゲームを始める作りで、ダウンロードの漏れを見つけるための機能です。取得元が無いパッケージも、同じように失敗します。

`TryCacheLoadAsync`は、ファイルが手元に無い場合は通信せず、`IsLoaded = false`を返します。

### 同梱フォルダーがURLのとき

Androidの`StreamingAssets`はAPKの中にあり、ファイルとして開けません。`BuiltinRoot`（`AssetPackageSource.LocalRoot`）に`://`を含むパスを渡すと、URLとして読み込みます。どのファイルが同梱されているかは、出力の`assetchel_files.txt`から判断します。

暗号化していないバンドルは、Unityがその場所から直接開きます。暗号化したバンドルと生データは、調整値の`BuiltinUrlFiles`で扱いを選びます。この扱いは、初期化とパッケージの追加のときの値で決まります。

| `BuiltinUrlFiles` | 扱い |
| --- | --- |
| `ReadToMemory`（既定） | 使うたびにメモリに読み込みます。暗号化したバンドルは、開いている間、そのサイズ分のメモリを使います |
| `CopyToCache` | 初めて使うときに`CacheRoot`へコピーし、以降はファイルとして使います。`CacheRoot`が無い場合は`ReadToMemory`と同じです |

`CopyToCache`でコピーするファイルは、まだコピーしていなくても手元にあるものとして扱い、`GetDownloadSize`にも含めません。

### WebMode

`AssetchelSetup.WebMode`が有効な場合（既定ではWebGLの場合のみ有効）は、ファイルを手元に保存せず、取得元のURLから直接開きます。暗号化したバンドルは開けず、事前ダウンロード（`CreatePredownload` / `DownloadAsync`）もできません。`IsDownloaded`は常に`false`を返します。URLからバンドルを開く処理と生データの取得には、ダウンロードと同じ再試行・タイムアウト・エラーの扱いが適用されます。

## 事前ダウンロード

通常の読み込みでは、`LoadAsync`が必要に応じてダウンロードするため、事前にダウンロードする必要はありません。初回のダウンロードのように、まとめてダウンロードする画面を表示するときに使います。

```csharp
using System;
using Assetchel;
using UnityEngine;
using UnityEngine.UI;

public sealed class DownloadScreen : MonoBehaviour
{
	[SerializeField] Slider m_Progress;
	PredownloadContext m_Download;

	public async void StartDownload()
	{
		// 作成した時点で、対象と合計サイズが決まる
		m_Download ??= AssetLoader.CreatePredownload(new[] { "base" });
		try
		{
			await m_Download.RunAsync();
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception error)
		{
			// もう一度StartDownloadを呼ぶと、ダウンロードが完了したファイルを飛ばして続きからダウンロードする
			Debug.LogException(error);
		}
	}

	void Update()
	{
		if (m_Download != null)
		{
			m_Progress.value = m_Download.Progress;
		}
	}
}
```

`CreatePredownload(packages, keys)`は、パッケージの全ファイルと、キーに必要なバンドル（依存バンドルを含む）または生データのうち、現在手元に無いものを対象にした`PredownloadContext`を作成します。引数は、どちらか一方を`null`にしてもかまいません。存在しないパッケージやキーを指定すると、例外になります。

| メンバー | 内容 |
| --- | --- |
| `RunAsync(options, progress, retryHandler)` | 残りのファイルをダウンロードします。1つでもダウンロードできなければ、ほかのファイルのダウンロードを終えてから失敗します（ダウンロードできた分は残ります） |
| `Cancel()` | 待機をやめます。ダウンロード中のファイルは、ダウンロードを終えて手元に残ります |
| `State` | `NotStarted` / `Running` / `Failed` / `Cancelled` / `Completed` |
| `Error` | 最後に失敗した理由 |
| `TotalBytes` / `TotalFiles` | 作成した時点で手元に無かったファイルの合計。後から変わりません |
| `DownloadedBytes` / `DownloadedFiles` | ダウンロードが完了した量。`DownloadedBytes`は、ダウンロード中のファイルの受信済みの量も含みます |
| `Progress` | 0〜1 |

- 失敗や取り消しの後に、同じcontextで`RunAsync`を呼び直すと、ダウンロードが完了したファイルを飛ばして、続きからダウンロードします。プログレスバーは止まったところから進みます（失敗したファイルは最初からダウンロードし直すため、その分だけ戻ります）。
- contextを作成した後に更新を適用するか、パッケージを削除した場合は、`RunAsync`が`InvalidOperationException`になります。古い版のファイルを対象にしているため、`CreatePredownload`で作成し直してください。
- `Progress`はダウンロード中のファイルの受信済みの量も含むため、毎フレーム読み取ると、なめらかに進みます。`RunAsync`の`progress`は、ファイルを1つダウンロードし終えるたびに、`AssetDownloadProgress`（`Files`、`TotalFiles`、`Bytes`、`TotalBytes`）を渡して呼ばれます。
- contextはメモリ上にだけ存在し、メインスレッドから使います。`Shutdown`や初期化のやり直しの後は使えません。アプリを起動し直した場合は、作成し直してください。
- `RunAsync`の`options`の`Priority`は、このダウンロードの優先度です（[優先度と同時実行数](#優先度と同時実行数)）。

| API | 動作 |
| --- | --- |
| `AssetLoader.GetDownloadSize(package)` | パッケージで、これからダウンロードするファイルの合計サイズを返します。`0`の場合、ダウンロードは不要です |
| `AssetLoader.DownloadAsync(package, options, progress)` | パッケージのファイルのうち、手元に無いものをすべてダウンロードします。処理内容は、`CreatePredownload`で作成して`RunAsync`を呼ぶのと同じです |
| `AssetLoader.IsDownloaded(key)` | そのキーに必要なバンドルがすべて手元にあるかどうかを返します |

## 優先度と同時実行数

ダウンロード、バンドルを開く処理、アセットの読み込みの各段階は、優先度付きの待ち行列と、同時実行数の上限を持ちます。空きができると、待っているもののうち、優先度が最も高いものから開始します。優先度が同じ場合は、最も古いものから開始します。

- 優先度は`AssetLoadOptions.Priority`（整数、既定は`0`）で指定し、値が大きいほど先に処理します。
- 1つのバンドルを複数の読み込みが待っている場合は、それらの優先度の最大値を使います。後から優先度の高い読み込みが合流した場合は、待ち行列の中で並べ直します。
- Unityに渡す処理では、`AsyncOperation.priority`に優先度を設定します。`0`未満の値は`0`にします。

| 調整値 | 内容 | 既定 |
| --- | --- | --- |
| `DownloadConcurrency` | 同時に進めるダウンロードの数 | `32` |
| `OpenConcurrency` | 同時に開くバンドルの数 | `8` |
| `ReadConcurrency` | Unityに同時に要求しておくアセット読み込みの数 | `32` |
| `DeliveryBudgetMs` | 1フレームで、完了した処理の継続（`await`の後の処理）を実行してよい時間（ms）。超えた場合、残りは次のフレームに回します。`0`は無制限 | `0` |

空いているときだけ進めたいダウンロード（バックグラウンドで行う一括ダウンロードなど）は、優先度を低くして後回しにできます。`DeferLowPriorityDownloads`をONにすると、`LowPriorityBelow`より低い優先度のダウンロードは、それ以上の優先度のダウンロードが実行されている間は開始しません。また、低い優先度のダウンロードだけが実行されているときも、同時実行数を`LowPriorityDownloadConcurrency`（既定は`1`）までに抑えます。

```csharp
AssetLoader.Tuning.DeferLowPriorityDownloads = true;   // LowPriorityBelowは既定の0
_ = AssetLoader.DownloadAsync("dlc_01", new AssetLoadOptions { Priority = -1 });
```

## 再試行

ダウンロードに失敗した場合は、規則に従って再試行します。目録のダウンロードにも同じ規則を使います。

| 失敗 | 再試行 |
| --- | --- |
| 通信エラー、タイムアウト、5xx、408、429、サイズが目録と異なる | する |
| 上記以外の4xx | しない |
| 保存の失敗（書き込めない、空き容量が無いなど） | しない |

`AssetRetryOptions`の項目と既定値（`AssetRetryOptions.Default`）は次のとおりです。

| 項目 | 内容 | 既定 |
| --- | --- | --- |
| `MaxCount` | 暗黙の再試行の回数（1組の中で、問い合わせずに再試行する回数） | `3` |
| `ExplicitCount` | 明示的な再試行を含めた組の数 | `3` |
| `InitialDelaySeconds` | 初回の待ち時間（秒） | `1` |
| `DelayMultiplier` | 再試行のたびに待ち時間を何倍にするか | `2` |
| `MaxDelaySeconds` | 待ち時間の上限（秒） | `30` |
| `Jitter` | 待ち時間に加えるゆらぎの幅（`0.2`なら±20%） | `0.2` |
| `TimeoutSeconds` | 応答が途絶えてから打ち切るまでの時間（秒）。`0`の場合は打ち切りません | `30` |

- 待ち時間は、`InitialDelaySeconds × DelayMultiplier^(n-1)`を`MaxDelaySeconds`で抑え、ゆらぎを加えたものです。429と503で`Retry-After`が秒数で返された場合は、その秒数だけ待ちます。
- タイムアウトは、受信した量が`TimeoutSeconds`の間増えなかった場合に打ち切ります。
- 端末がネットワークに接続されていない（`Application.internetReachability`が`NotReachable`）ときの失敗は、回数に数えず、接続されるまで待ってから再試行します。

`AssetRetryOptions`は構造体なので、一部だけ変更する場合は、既定値から作成してください。

```csharp
var retry = AssetRetryOptions.Default;
retry.MaxCount = 1;
retry.TimeoutSeconds = 10;
var data = await AssetLoader.LoadAsync<TextAsset>("master", this, new AssetLoadOptions { Retry = retry });
```

### 明示的な再試行

暗黙の再試行を使い切ると、`AssetLoader.RetryHandler`に問い合わせ（`AssetchelRetryRequest`）を渡します。`Retry()`を呼ぶと次の組を始め、`Abort()`を呼ぶとその場で失敗にします。試行回数は最大で`(MaxCount + 1) × ExplicitCount`回です（暗黙の再試行が2回、組が3つなら9回）。`RetryHandler`が無い場合や、`ExplicitCount`が`0`か`1`の場合は、1組だけです。

```csharp
AssetchelRetryRequest m_PendingRetry;

void Awake()
{
	AssetLoader.RetryHandler = request =>
	{
		// 「通信エラー。再試行しますか」の画面を表示し、ボタンからRetry()かAbort()を呼ぶ
		m_PendingRetry = request;
		Debug.Log($"Download failed: {request.Errors[0]}");
	};
}

public void OnRetryButton() => m_PendingRetry?.Retry();
public void OnCancelButton() => m_PendingRetry?.Abort();
```

- 応答を待っている間に暗黙の再試行を使い切ったほかのダウンロード（目録を含む）は、同じ問い合わせに加わります。`Errors`の末尾に追加され、2件目からは`ErrorAdded`イベントが呼ばれます。応答は、加わったすべてのダウンロードに適用されます。`RetryHandler`が呼ばれるのは、問い合わせを作るときの1回だけです。
- 応答を待っている間は、問い合わせに加わったダウンロードだけが止まります。応答しなければ、待ち続けます。応答は、どのスレッドから行ってもかまいません。
- 一括ダウンロードの`RunAsync`に`retryHandler`を渡すと、その一括ダウンロードのファイルだけで別の問い合わせを作ります。渡さない場合は`AssetLoader.RetryHandler`を使いますが、問い合わせは、その一括ダウンロード用に別に作ります。応答する前に一括ダウンロードを取り消すと、そのファイルは問い合わせから外れ、ほかの読み込みが待っていれば、ダウンロードし直します。
- 組を使い切った後は、エラーの扱いに従います（次の節）。

## エラー

### Errorイベント

すべてのエラーは`AssetLoader.Error`に通知されます。再試行する前の失敗も通知し、その場合は`WillRetry`が`true`になります。取り消し（利用側による取り消し、所有者の破棄、終了）は失敗ではないため、通知しません。登録した処理が例外を投げても、ライブラリの処理は止まりません。

```csharp
AssetLoader.Error += error =>
{
	if (!error.WillRetry)
	{
		Debug.LogWarning(error.ToString());
	}
};
```

| 項目 | 内容 |
| --- | --- |
| `Kind` | エラーの種類 |
| `Subject` | キー、バンドル名、パッケージ名など、エラーの対象 |
| `Url` | ダウンロードのURL |
| `Attempt` | 何回目の試行で起きたか（1から数えます） |
| `ResponseCode` | HTTPの応答コード。通信以外のエラーでは`0` |
| `Exception` | 例外 |
| `WillRetry` | この後に再試行するかどうか |
| `Offline` | 端末がネットワークに接続されていないために失敗したかどうか |
| `FreeStorageBytes` | キャッシュフォルダーがある領域の空き容量（バイト）。ダウンロードと保存のエラーで、空き容量を取得できた場合にだけ入ります |
| `RequestResult` | ダウンロードの`UnityWebRequest.Result`。通信以外のエラーでは`null` |

| `AssetchelErrorKind` | 例 |
| --- | --- |
| `Catalog` | バージョンファイルや目録をダウンロードできない |
| `Download` | 通信エラー、タイムアウト、HTTPエラー、サイズの不一致 |
| `Storage` | 書き込めない、空き容量が無い |
| `OpenBundle` | バンドルが壊れている、復号できない、照合で一致しない |
| `NotDownloaded` | 読み込みの途中でダウンロードしない設定で、ファイルが手元に無い |
| `LoadAsset` | キーが目録に無い、型が一致しない |

### エラーの扱い

失敗したときの扱いは、調整値の`CatalogErrors`（目録のダウンロード）、`DownloadErrors`（ダウンロード）、`OpenErrors`（バンドルを開く処理）で決まります。`AssetLoadOptions.ErrorHandling`を指定すると、その読み込みのダウンロードと、バンドルを開く処理の両方に適用されます。`AddPackageAsync`の`options`は、目録のダウンロードに適用されます。

| `AssetErrorHandling` | ダウンロード・目録のダウンロード | バンドルを開く処理 |
| --- | --- | --- |
| `Retry` | 再試行し、再試行が尽きたら失敗 | 失敗 |
| `Redownload` | `Retry`と同じ | 手元のファイルを削除してダウンロードし直す（1回）。それでも開けなければ失敗 |
| `Fail` | 再試行せずに失敗 | 失敗 |
| `Ask` | 再試行し、再試行が尽きたら`ErrorHandler`に問い合わせる | 失敗 |

既定では、目録のダウンロードとダウンロードは`Ask`、バンドルを開く処理は`Redownload`です。再試行しない失敗（408と429を除く4xx、保存の失敗）は、扱いにかかわらず、その場で失敗にします。`Redownload`でも、同梱したファイル、`WebMode`、取得元が無いパッケージの場合は、ダウンロードし直さずに失敗にします。

`AssetLoader.ErrorHandler`は、`Ask`で再試行が尽きたときに呼ばれます。`true`を返すと最初からダウンロードし直し、`false`を返すと失敗にします。登録されていない場合は失敗にします。応答を待っている間は、そのファイルだけが止まります。ファイルごとに呼ばれるため、画面を表示する場合は、1つの応答を共有してください。

```csharp
[SerializeField] GameObject m_ErrorPanel;
TaskCompletionSource<bool> m_Answer;

void Awake()
{
	AssetLoader.ErrorHandler = error =>
	{
		if (m_Answer == null || m_Answer.Task.IsCompleted)
		{
			m_Answer = new TaskCompletionSource<bool>();
			m_ErrorPanel.SetActive(true);
		}
		return new ValueTask<bool>(m_Answer.Task);
	};
}

public void OnRetryButton()
{
	m_ErrorPanel.SetActive(false);
	m_Answer?.TrySetResult(true);
}

public void OnGiveUpButton()
{
	m_ErrorPanel.SetActive(false);
	m_Answer?.TrySetResult(false);
}
```

### 例外

| 例外 | 場面 |
| --- | --- |
| `AssetKeyNotFoundException` | キーが目録に無い（`Key`） |
| `AssetNotDownloadedException` | ダウンロードしない設定で、ファイルが手元に無い（`Key`、`Bundles`、`Bytes`） |
| `AssetBundleLoadException` | バンドルや生データのダウンロード、または開く処理に失敗した（`Bundle`） |
| `InvalidOperationException` | 指定した型のアセットがバンドルに無い（`Asset is not in the bundle`）、初期化前の呼び出し、使い方の誤り |
| `OperationCanceledException` | 取り消した、所有者が破棄された、終了した |
| `IOException` | 目録を取得できなかった |
| `FormatException` | 目録の形式が異なる |

## 照合

調整値の`VerifyCrc`をONにすると、ダウンロードしたファイルを初めて使うときに照合します。

- バンドルは、開くときに目録の`Crc`をUnityに渡して照合します。一致しなければ「バンドルを開く処理」の失敗となり、既定ではダウンロードし直します。
- 生データは、使う前にMD5を目録の`Hash`と比較します。一致しなければ1回だけダウンロードし直します（ダウンロードしない設定の場合は失敗します）。
- 同梱したファイルは照合しません。`WebMode`では、バンドルはURLから開くときに`Crc`を渡し、生データは照合しません。
- 一度照合に通ったファイルは、`VerificationLifetimeSeconds`の間は照合しません。既定の`0`の場合は開くたびに照合し、負の値の場合は、その起動の間は照合し直しません。照合の記録は実行中だけ保持し、起動をまたいでは保持しません。

`VerifyCrc`に関係なく、ダウンロードしたファイルのサイズは常に目録と比較します。

## ヘッダーと証明書

取得元へのリクエスト（バージョンファイル、目録、バンドル、生データ）には、`Headers`、`ValidateCertificate`、`PrepareRequest`の順に適用します。

```csharp
static string s_Token;   // アプリが更新する認証のトークン

static AssetchelSetup CreateSetup(string cacheRoot, string remoteUrl)
{
	return new AssetchelSetup
	{
		CacheRoot = cacheRoot,
		RemoteBaseUrl = remoteUrl,
		Headers = new Dictionary<string, string> { ["X-App-Version"] = Application.version },
		PrepareRequest = (request, info) =>
		{
			// リクエストごとに呼ばれるので、期限のあるトークンも、その時点の値を付けられる
			if (info.Package == "dlc_01")
			{
				request.SetRequestHeader("Authorization", "Bearer " + s_Token);
			}
		},
	};
}
```

`PrepareRequest`に渡される`AssetchelRequestInfo`の項目は次のとおりです。

| 項目 | 内容 |
| --- | --- |
| `Kind` | `Version` / `Catalog` / `Bundle` / `Raw` |
| `Package` | パッケージ名 |
| `FileName` | ファイル名 |
| `Bundle` | バンドル名（ハッシュを付ける前の名前）。バンドルでなければ`null` |
| `Key` | ダウンロードのきっかけになったキー。バンドルは多くのキーで共有されるため、待っている最初の読み込みのキーになります。生データの場合はそのキーです。バージョンファイルと目録の場合は`null`で、待っている読み込みが無いバンドル（一括ダウンロードなど）の場合も`null`です |

`ValidateCertificate`を指定すると、サーバーの証明書を検証するコールバックとして使われます。`AssetchelCertificateQuery`（`Url`、`Request`、`Certificate`。`Certificate`はDER形式のバイト列）を受け取り、`true`を返すと受け入れます。メインスレッドから呼ばれるとは限りません。例外を投げた場合は受け入れません。指定しない場合は、OSの検証に任せます。

## 空き容量

ダウンロードと保存のエラーには、`CacheRoot`がある領域の空き容量を`FreeStorageBytes`として付けます。空き容量が不足しているかどうかの判断は、アプリに任せます。

既定では、Androidは`StatFs`、WindowsのスタンドアロンとEditorは`GetDiskFreeSpaceEx`で取得し、iOSは取得しません（`null`）。それ以外のプラットフォーム（UWPを含む）は`DriveInfo`で取得しますが、IL2CPPでは`DriveInfo`で空き容量を取得できないため、`null`になります。必要な場合は、`AssetchelSetup.FreeStorageProvider`で取得方法を差し替えてください。`AssetchelStorageQuery`（`Root`、`Kind`、`Subject`）を受け取り、空き容量のバイト数を返します。分からない場合は`null`を返します。

## 障害の注入

`AssetLoader.DevelopmentFaults`に`AssetchelDevelopmentFaults`を設定すると、ダウンロードを意図的に失敗させて、エラー画面や再試行の動作を確認できます。Editorと開発ビルドでのみ有効で、製品ビルドでは設定しても何もしません。

| 項目 | 内容 |
| --- | --- |
| `DownloadFailureRate` | この割合（0〜1）でダウンロードを失敗させます |
| `ForcedStatus` | 失敗させるときのHTTPの応答コード。`0`の場合は通信エラーにします |
| `UrlContains` | URLにこの文字列を含むものにだけ適用します。空の場合はすべてに適用します |
| `DelaySeconds` | 応答をこの秒数だけ遅らせます |
| `TruncateBytes` | 受信したファイルをこのバイト数で切り詰めます。`0`の場合は切り詰めません |
| `Offline` | 端末がネットワークに接続されていない状態を再現します |

```csharp
AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503, UrlContains = "dlc_01" };
```
