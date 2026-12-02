# 読み込み

実行時の入口は`AssetLoader`（staticクラス）です。`using Assetchel;`を書いて使用します。読み込むときは必ず所有者を渡します。所有者が破棄されるか解放されると、使っていたバンドルを閉じます。

## 初期化

```csharp
using System.IO;
using Assetchel;
using UnityEngine;

public sealed class Boot : MonoBehaviour
{
	async void Start()
	{
		await AssetLoader.InitializeAsync(new AssetchelSetup
		{
			BuiltinRoot = Path.Combine(Application.streamingAssetsPath, "Assetchel"),
			CacheRoot = Path.Combine(Application.persistentDataPath, "Assetchel"),
			RemoteBaseUrl = "https://cdn.example.com/game/Android/release",
		});
		var texture = await AssetLoader.LoadAsync<Texture2D>("checker", this);
	}
}
```

`InitializeAsync`は、最初のパッケージ（`Package`、既定は`base`）の目録を読み込み、手元のフォルダーにあるファイルを列挙して、読み込みを始められる状態にします。目録は、**キャッシュフォルダー（`CacheRoot`）→ 同梱フォルダー（`BuiltinRoot`）→ 取得元（`RemoteBaseUrl`）**の順に探します。

- 初期化は1回だけ行えます。2回目の呼び出しや、別の`InitializeAsync`の途中での呼び出しは、例外になります。初期化をやり直す場合は、先に`Shutdown`を呼び出してください。
- 引数の`CancellationToken`は、取得元からの目録のダウンロードを取り消します。取り消した場合、初期化は行われません。
- `Initialize(setup)`は、同期で初期化するメソッドです。手元（`CacheRoot`または`BuiltinRoot`）に目録が必要です。Editorのツールなど、完了を待てない場面で使います。WebGLでは、URLの同梱フォルダーを同期で読めないため、`NotSupportedException`になります。
- `IsInitialized`で、初期化済みかどうかを確認できます。初期化前に読み込みなどを呼び出すと、`InvalidOperationException`になります。
- `InitializeAsync`と`Initialize`は、最初に`InitializeResources`も呼び出します。Resourcesから読むキーは、バンドルの初期化に失敗しても、`Shutdown`の後でも読み込めます（[Resources](resources.md)）。

### AssetchelSetup

| 項目 | 内容 | 既定 |
| --- | --- | --- |
| `Package` | 最初に追加するパッケージ | `base` |
| `BuiltinRoot` | 同梱フォルダー。ここにあるファイルは、最初から手元にあるものとして扱います。`://`を含む場合は、URLとして読み込みます（Androidの`StreamingAssets`） | 無し |
| `CacheRoot` | キャッシュフォルダー（ダウンロードしたファイルの保存先）。ダウンロードする場合は必須です | 無し |
| `RemoteBaseUrl` | 取得元のURL。末尾に`/`を付けません。`null`の場合はダウンロードしません | 無し |
| `Crypto` | 暗号化したバンドルと生データの復号に使う実装（[暗号化](encryption.md)） | 無し |
| `Headers` | 取得元へのすべてのリクエストに付けるヘッダー | 無し |
| `PrepareRequest` | リクエストを送る前に呼ばれるコールバック | 無し |
| `ValidateCertificate` | サーバーの証明書を検証するコールバック | 無し |
| `FreeStorageProvider` | 空き容量の取得方法の差し替え | 無し |
| `Tuning` | 調整値 | 無し |
| `Config` | 実行時の設定アセット | 無し |
| `WebMode` | ファイルを手元に保存せず、取得元のURLから直接開くかどうか | WebGLの場合のみ有効 |

`Headers`以降の、ダウンロードに関わる項目については[ダウンロード](download.md)を参照してください。

`CacheRoot`には、ダウンロードしたファイルのほかに、目録と記録のファイルも置きます（[目録の形式](catalog-format.md#キャッシュフォルダー)）。キャッシュの削除（`CleanCache`）は、このフォルダー内にある、目録に載っていないファイルをすべて削除するため、ほかの用途と共用しないでください。

`WebMode`では、暗号化したバンドルを開けず、`CreatePredownload` / `DownloadAsync`も使えません（`NotSupportedException`）。

### 調整値（AssetchelTuning）

調整値には`AssetchelSetup.Tuning`を使います。指定が無ければ`AssetchelSetup.Config`の現在のプラットフォームの値を、それも無ければ既定値を使います。初期化の後は`AssetLoader.Tuning`で読み書きでき、差し替えると次のフレームから反映されます。

| 項目 | 内容 | 既定 |
| --- | --- | --- |
| `DownloadConcurrency` | 同時に進めるダウンロードの数 | `32` |
| `DeferLowPriorityDownloads` | 優先度の低いダウンロードを後回しにするかどうか | OFF |
| `LowPriorityBelow` | この値より低い優先度を、低い優先度として扱います | `0` |
| `LowPriorityDownloadConcurrency` | 優先度の低いダウンロードだけが実行されているときの同時実行数 | `1` |
| `OpenConcurrency` | 同時に開くバンドルの数 | `8` |
| `ReadConcurrency` | Unityに同時に要求しておくアセット読み込みの数 | `32` |
| `DeliveryBudgetMs` | 1フレームで、完了した処理の継続（`await`の後の処理）を実行してよい時間（ms）。`0`は無制限 | `0` |
| `VerifyCrc` | ダウンロードしたファイルを照合するかどうか | OFF |
| `VerificationLifetimeSeconds` | 照合に通ってから、もう一度照合するまでの秒数 | `0` |
| `DownloadOnLoad` | 手元に無いバンドルを、読み込みの途中でダウンロードするかどうか | ON |
| `UnloadDelaySeconds` | 使われなくなってから閉じ始めるまでの秒数。負の値の場合は、`UnloadUnused`を呼ぶまで閉じません | `10` |
| `UnloadConcurrency` | 同時に進める`UnloadAsync`の数 | `32` |
| `UnloadBudgetMs` | 1フレームで、バンドルを閉じる処理の開始に使ってよい時間（ms）。`0`は無制限 | `4` |
| `UnloadObjects` | バンドルを閉じるときに、読み込んだアセットも破棄するかどうか | `Destroy` |
| `UnloadScope` | `UnloadObjects`の指定を依存バンドルにも適用するかどうか | `IncludeDependencies` |
| `Retry` | 再試行の規則 | `AssetRetryOptions.Default` |
| `CatalogErrors` | 目録のダウンロードに失敗したときの扱い | `Ask` |
| `DownloadErrors` | ダウンロードに失敗したときの扱い | `Ask` |
| `OpenErrors` | バンドルを開けなかったときの扱い | `Redownload` |
| `BuiltinUrlFiles` | 同梱フォルダーがURLの場合に、暗号化したバンドルと生データをどのように読み込むか | `ReadToMemory` |

ダウンロード・優先度・照合・エラーに関する項目の詳細は、[ダウンロード](download.md)を参照してください。

`AssetchelRuntimeConfig`（**Assets/Create/Assetchel/Runtime Config**）は、既定値（`Default`）とプラットフォームごとの上書き（`Overrides`）を持つアセットです。`AssetchelSetup.Config`に渡すと、`Application.platform`に合う上書きを使い、無ければ`Default`のコピーを使います。

Unity側の設定（`Application.backgroundLoadingPriority`など）は、ライブラリからは変更しません。

## 読み込み

```csharp
var texture = await AssetLoader.LoadAsync<Texture2D>("checker", this);
var clip = await AssetLoader.LoadAsync<AudioClip>("tone", gameObject, new AssetLoadOptions { Priority = 10 });
```

| API | 動作 |
| --- | --- |
| `LoadAsync<T>(key, owner, options)` | アセットを読み込みます。手元に無ければ、ダウンロードしてから読み込みます |
| `TryCacheLoadAsync<T>(key, owner, options)` | 手元にあれば読み込みます。無ければ通信せず、`IsLoaded = false`をすぐに返します |
| `PreloadAsync(keys, owner, options)` | 多数のキーの主アセットをまとめて読み込みます。完了は1回です |
| `PreloadScopeAsync(keys, options)` | `AssetScope`を作成して`PreloadAsync`を行い、その`AssetScope`を返します |
| `IsDownloaded(key)` | そのキーに必要なバンドルがすべて手元にあるかどうかを返します。通信はしません |

`key`の代わりに`AssetRef<T>`を渡すオーバーロードもあります。`owner`には、`GameObject` / `Component` / `AssetScope`のいずれかを渡します。

- 返される`ValueTask`は**1回だけ**待機できます。2回待機する場合や、複数をまとめて待機する場合は、`AsTask()`で`Task`に変換してください。
- 読み込み済みのアセットの場合は、完了済みの`ValueTask`をすぐに返します。それ以外の場合、継続は、読み込みが完了したフレームの中でメインスレッドで実行されます。
- 同じキーと型の読み込みが進行中であれば、それに合流します。同じバンドルを二重にダウンロードしたり、開いたりすることはありません。
- キーが目録に無い場合は`AssetKeyNotFoundException`、そのキーに`T`型のアセットが無い場合は`InvalidOperationException`で失敗します。
- 所有者が`null`、破棄済み、`Dispose`済みの場合は、呼び出した時点で例外になります。
- Resourcesから読むキーは、参照カウントの対象にしないなど、扱いが異なります（[Resources](resources.md#読み込み)）。
- Editorでは、プロジェクトにあるアセットをAssetDatabaseから読み込むことがあります。その場合は完了済みの`ValueTask`を返し、参照カウントの対象にしません（[Editor](editor.md)）。

`PreloadAsync`は型を指定せず、各キーの主アセットを読み込みます。1つでも失敗すると全体を失敗とし、読み込めた分も解放します。読み込みが終わった後の`LoadAsync(key, owner)`は、すぐに完了します。主アセットと異なる型のアセットは、後から`LoadAsync<T>`を呼ぶと、開いているバンドルから読み込みます。

```csharp
using var scope = await AssetLoader.PreloadScopeAsync(new[] { "checker", "gradient", "noise" });
var noise = await AssetLoader.LoadAsync<Texture2D>("noise", scope);   // すぐに完了する
```

### AssetLoadOptions

読み込みごとの指定です。指定しなかった項目は、調整値に従います。

| 項目 | 内容 |
| --- | --- |
| `Priority` | 大きいほど先に処理します。既定は`0` |
| `ErrorHandling` | ダウンロードと、バンドルを開く処理に失敗したときの扱い（[ダウンロード](download.md#エラー)） |
| `Retry` | 再試行の規則。`null`の場合は調整値の`Retry` |
| `UnloadObjects` | `Default` / `Destroy` / `Keep` |
| `UnloadScope` | `Default` / `IncludeDependencies` / `BundleOnly` |
| `DownloadOnLoad` | `Default` / `Allow` / `Deny`。`Deny`の場合、手元に無いときは`AssetNotDownloadedException`で失敗します |
| `Cancellation` | 取り消し。取り消すと`OperationCanceledException`で終了します |
| `Instantiation` | `InstantiateAsync`でのインスタンスの生成方法 |

ダウンロードの規則（`ErrorHandling`と`Retry`）には、そのファイルを最初に要求した読み込みの指定が使われます。

### インスタンスの生成

```csharp
var instance = await AssetLoader.InstantiateAsync("Vehicles/Cart", parent);
```

`InstantiateAsync(key, parent, options)`は、プレハブを読み込んでインスタンスを生成します。生成したインスタンス自身が元のプレハブの所有者になるため、インスタンスを破棄すると、プレハブも解放されます。

| `Instantiation` | 生成 |
| --- | --- |
| `Instantiate`（既定） | `Object.Instantiate`。読み込んだ後、すぐに生成します。`Awake`と`OnEnable`は生成の中で実行されます |
| `InstantiateAsync` | `Object.InstantiateAsync`。生成を後のフレームに分割し、生成の途中でも取り消せます。取り消した場合は、生成したものを破棄します。Unityが生成を打ち切った場合（生成中に親が破棄されたなど）は、`OperationCanceledException`になります。Playモード外では`Instantiate`と同じです |

### シーン

```csharp
Scene scene = await AssetLoader.LoadSceneAsync("Field", LoadSceneMode.Additive);
```

`LoadSceneAsync(key, mode, options)`は、シーンを読み込みます。所有者は渡しません。シーンが閉じられると、使っていたバンドルを解放します。Playモード中にのみ使えます。シーンではないキーを渡すと、`InvalidOperationException`になります。

Unityのシーンの読み込みは途中で止められないため、取り消しは読み込みが終わってから反映されます。`Additive`で読み込んだシーンは、閉じてから`OperationCanceledException`で終了します。`Single`で読み込んだシーンは閉じられないため、取り消しを無視してそのまま返します。

### 生データ

```csharp
byte[] json = await AssetLoader.LoadRawAsync("master", this);
string moviePath = await AssetLoader.GetRawPathAsync("opening", this);
```

| API | 動作 |
| --- | --- |
| `LoadRawAsync(key, owner, options)` | 生データを`byte[]`で読み込みます。暗号化されている場合は、復号したデータを返します |
| `GetRawPathAsync(key, owner, options)` | 生データのファイルのパスを返します。動画のように、パスを渡して再生するものに使います |

- `GetRawPathAsync`は、手元にある暗号化されていないファイルであれば、そのパスを返します。このファイルは所有者に結び付け、所有者が解放するまでは`CleanCache`でも削除しません。暗号化されている場合は、`Application.temporaryCachePath/Assetchel`に復号して、そのパスを返します。同梱フォルダーがURLの場合も、暗号化の有無にかかわらず、そこに書き出します。書き出したファイルは所有者に結び付け、そのファイルを使うすべての所有者が解放したら削除します。更新を適用した後に同じ生データのパスを取得した場合も、同じファイルを使う所有者として数えます。
- `WebMode`では、`GetRawPathAsync`は取得元のURLを返します。暗号化した生データの場合は、`NotSupportedException`になります。
- 生データには、読み込み済みのデータを管理する表がありません。`LoadRawAsync`は、呼び出すたびにファイルを読み込みます。

## 所有者と解放

| 所有者 | 解放の時期 |
| --- | --- |
| `GameObject` | 破棄されたとき |
| `Component` | 破棄されたとき（GameObjectが残っていても） |
| `AssetScope` | `Dispose`したとき。GameObjectを持たない場所（サービス、ScriptableObject）で使います |
| シーン | シーンが閉じられたとき（`LoadSceneAsync`） |

GameObjectとComponentの破棄は、毎フレームの確認で検出します。一度も有効にならなかったGameObjectも検出できます。読み込みの途中で所有者が破棄された場合、その読み込みは`OperationCanceledException`で終了します。

```csharp
var scope = new AssetScope("Title");
var logo = await AssetLoader.LoadAsync<Sprite>("title/logo", scope);
// ...
scope.Dispose();   // この所有者で読み込んだものをすべて解放する
```

`AssetLoader.ReleaseAll()`は、すべての所有者の読み込みを解放します。

### バンドルを閉じる

参照カウントはバンドル単位です。1回の読み込みごとに、主バンドルとその依存バンドルの参照カウントを1つずつ増やし、所有者が解放すると1つずつ減らします。参照カウントが0になったバンドルは閉じるまでの待機状態になり、`UnloadDelaySeconds`（既定は10秒）が過ぎると`UnloadAsync`で閉じられます。待機中に同じバンドルを使う読み込みが来た場合は、開き直さずにそのまま使います。

`AssetLoader.UnloadUnused()`は、猶予時間を待たずに、待機中のバンドルをすべて閉じます。

閉じ方は、2つの指定で決まります。全体の既定は調整値で、読み込みごとの指定は`AssetLoadOptions`で行います。

| 指定 | 値 | 内容 |
| --- | --- | --- |
| `UnloadObjects` | `Destroy` | `Unload(true)`。読み込んだアセットも破棄します |
|  | `Keep` | `Unload(false)`。読み込んだアセットは、バンドルから切り離されて残ります |
| `UnloadScope` | `IncludeDependencies` | `UnloadObjects`の指定を、その読み込みが使う依存バンドルにも適用します |
|  | `BundleOnly` | 主バンドルだけに適用します。依存バンドルは全体の既定に従います |

- 開いている間に、1つでも`Keep`の読み込みが使ったバンドルは、`Unload(false)`で閉じます。
- `Keep`で残ったアセットは、ライブラリからは解放しません。`Resources.UnloadUnusedAssets`などで解放してください。
- `Destroy`の場合は、所有者と、実際にアセットを使う側を一致させてください。Aを所有者として読み込んだアセットをBに渡すと、Aが解放した後で、Bからそのアセットが失われます。

Playモード中は、読み込み済みのアセットへの参照を、`DontDestroyOnLoad`のシーンに置かれる`RuntimeAssetchel`にも持たせます。これは、読み込んだ直後、利用側が参照を持つ前に、`Resources.UnloadUnusedAssets`で解放されないようにするためです。この参照は、バンドルを閉じると外します。Editorでは、`RuntimeAssetchel`のインスペクターで現在の状態（パッケージ、開いているバンドル、ダウンロード中のファイル、読み込み済みのアセット、所有者ごとの読み込み）を確認できます。

## AssetRefとSceneRef

インスペクターで指定し、必要になってから読み込むアセットは、`AssetRef<T>`で保持します。中身は公開エントリのキーです。シーンには`SceneRef`を使います。

```csharp
using Assetchel;
using UnityEngine;
using UnityEngine.SceneManagement;

public sealed class Enemy : MonoBehaviour
{
	[SerializeField] AssetRef<GameObject> m_Effect;
	[SerializeField] SceneRef m_Stage;

	async void Start()
	{
		var effect = await AssetLoader.LoadAsync(m_Effect, this);
		await AssetLoader.LoadSceneAsync(m_Stage, LoadSceneMode.Additive);
	}
}
```

- 読み込むときは、現在のバリアントで選び直します。日本語のテキストを指していても、英語に切り替えていれば英語のテキストを読み込みます。
- Editorでは、アセットのGUIDも保持するため、キーが古くなったときにGUIDからキーを調べ直せます（[Editor](editor.md#assetrefのインスペクター)）。PlayerにはGUIDを含めません。
- `IsValid`は、キーが空でないかどうかを返します。比較はキーだけで行います（`null`と空文字列は等しいものとみなします）。
- コードからは、`new AssetRef<Texture2D>("checker")`で作成できます。

## バリアントの切り替え

```csharp
AssetLoader.SetVariant("locale", "ja");
```

以降の読み込みに反映されます。読み込み済みのアセットは差し替えません。`null`を渡すと、指定を解除します。バリアントは初期化の前でも設定でき、`Shutdown`しても残ります（Resourcesから読むものにも使うため）。EditorのPlayモードを終了すると、指定は消えます。選び方は[目録の形式](catalog-format.md#バリアントの選び方)を参照してください。

## 終了

| API | 動作 |
| --- | --- |
| `Shutdown()` | すべてのバンドルを閉じて停止します。読み込み中のものは、その場で終了させてから閉じます |
| `ShutdownAsync()` | 読み込み中のUnityの処理が終わるのを、フレームを進めながら待ち、すべてのバンドルを`UnloadAsync`で閉じ始めます。閉じ終わるのは待ちません |

- どちらの場合も、残っている読み込みは`OperationCanceledException`で終了します。解放されていない読み込みが残っていても失敗にはせず、その一覧を警告としてログに出力します。
- `ShutdownAsync`の後の`InitializeAsync`は、バンドルを閉じ終わるのを待ってから始まります（同じバンドルを2つ同時に開けないため）。同期の`Initialize`は、`ShutdownAsync`が終わっていなければ例外になります。
- アプリの終了時と、EditorのPlayモードの終了時には、自動的に`Shutdown`します。

## 状態の確認

| メンバー | 内容 |
| --- | --- |
| `Packages` | 追加済みのパッケージの名前 |
| `OpenBundleCount` | 開いているバンドルの数（閉じている途中のものを含む） |
| `LeaseCount` | 解放されていない読み込みの数 |
| `DescribeLeases()` | 解放されていない読み込みの一覧（キーと所有者） |
| `AnchoredCount` | Playモード中に`RuntimeAssetchel`が参照を持っているアセットの数 |
| `BundlesOpened` / `BundlesDownloaded` / `AssetsRead` | これまでに開いたバンドル、ダウンロードしたバンドル、Unityに読み込ませたアセットの累計数 |
| `UnloadingCount` | 前回の`ShutdownAsync`で閉じ始め、まだ閉じ終わっていないバンドルの数 |

## 依存のグラフ（Assetchel.Graph）

読み込んだ内容によって次に読み込むキーが決まるもの（モーションのデータにSEのキーが書かれている場合など）は、`Assetchel.Graph`アセンブリの`AssetGraph`で読み込みます。文字列のキーはバンドルの依存関係に現れないため、読み込んだ後でなければ、次に何を読み込むかが分かりません。

アセットの型に`IAssetDependencies`を実装し、読み込むものをローダーに登録します。

```csharp
using Assetchel;
using Assetchel.Graph;
using UnityEngine;

public sealed class MotionData : ScriptableObject, IAssetDependencies
{
	public AssetRef<AudioClip>[] Se;
	public string[] VoiceKeys;

	public void RegisterDependencies(AssetGraphLoader loader)
	{
		foreach (var se in Se) loader.Add(se);
		foreach (var key in VoiceKeys) loader.Add<AudioClip>(key);
	}
}
```

アセットの型を変更できない場合は、型の外から登録します。この登録は派生型にも適用され、返された`IDisposable`を破棄すると解除されます。

```csharp
// アプリ側の型。IAssetDependenciesは実装していない
public sealed class CharacterData : ScriptableObject
{
	public AssetRef<GameObject> Model;
	public AssetRef<MotionData>[] Motions;
}

var registration = AssetGraph.Register<CharacterData>((chara, loader) =>
{
	loader.Add(chara.Model);
	foreach (var motion in chara.Motions) loader.Add(motion);
});
```

読み込むときは、起点（ルート）を渡して待機し、結果の`AssetHolder`から同期で取り出します。

```csharp
// m_MotionはAssetRef<MotionData>
AssetHolder holder = await AssetGraph.LoadAsync(m_Motion, this);
MotionData motion = holder.Resolve(m_Motion);
AudioClip se = holder.Resolve(motion.Se[0]);
```

- 登録したものは、その場で`AssetLoader.LoadAsync`に渡されるため、判明した時点から並行して読み込みが進みます。登録済みのもの（キーと型の組）は読み飛ばすため、循環があっても処理は終了します。空の`AssetRef`は無視します。
- 寿命は、すべて読み込めた時点で、最初に渡した所有者に結び付きます。`AssetHolder`は取り出すための索引で、寿命は持ちません。
- 1つでも失敗すると、すべての読み込みを待ってから、読み込めた分も解放し、最初の失敗を例外として投げます。
- 読み込みの途中で所有者が破棄されると、それ以上は読み込まず、読み込めた分を解放して`OperationCanceledException`を投げます。
- `Resolve`で読み込んでいないものを指定すると、`KeyNotFoundException`になります。`TryResolve`もあります。
- ルートは、`AssetRef<T>`か、キーと型（`AssetGraph.LoadAsync<T>(key, owner, options)`）で渡します。
- `RegisterDependencies`の外、つまり読み込みが終わった後に`Add`すると、例外になります。

利用側のasmdefから使う場合は、`Assetchel.Graph`への参照を追加してください。
