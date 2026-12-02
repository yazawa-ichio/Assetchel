# Editor

## Editorでの読み込み方法

Editorの`AssetLoader`は、キーごとに、プロジェクトのアセットをAssetDatabaseから読み込むか、ビルドしたバンドルから読み込むかを決めます。どちらの場合も、利用側のコードは同じです。

1. AssetDatabaseから読み込む状態で、パッケージが「ビルドしたバンドルから読み込む」設定ではなく、プロジェクトにそのアセットがある場合は、AssetDatabaseから読み込みます。
2. それ以外の場合は、ビルドしたバンドルから読み込みます。

| 場面 | AssetDatabaseから読み込むか |
| --- | --- |
| Playモード外 | 常に読み込みます |
| Playモード中 | `IAssetchelEditorHook.UseAssetDatabaseInPlayMode`に従います。既定ではユーザーごとの設定（既定はON）に従います |

- キーは**目録から検索します**。AssetDatabaseから読み込む場合も、初期化にはビルドした目録が必要です。目録のGUIDでプロジェクトのアセットを探すため、ビルドの後にアセットを移動しても読み込めます。ビルドの後に追加したキーは、ビルドし直すまで使えません。
- AssetDatabaseから読み込んだものは、完了済みの`ValueTask`で返し、参照カウントの対象にしません。所有者は受け取りますが、解放してもバンドルの参照カウントは変わりません。
- Playモード外でビルドしたバンドルから読み込む場合は、同期で開いて、完了済みの`ValueTask`を返します。ダウンロードはしないため、ファイルが手元に無ければ`AssetNotDownloadedException`になります。開いたバンドルは参照カウントの対象にせず、Editor側でまとめて保持し、スクリプトの再読み込み時、Playモードに入るとき、`Shutdown`のときに閉じます。これらのバンドルは`AssetchelEditor`と共有します。
- `LoadSceneAsync`は、Playモード中にのみ使えます。AssetDatabaseから読み込む場合は、`EditorSceneManager.LoadSceneAsyncInPlayMode`で読み込みます。
- 生データはAssetDatabaseを通らず、常にファイルから読み込みます。
- Resourcesから読むキーは、Editorでも`Resources.Load`で読み込みます。キーは、ビルドした目録ではなく規則から求めるため、ビルドしていなくても読めます（[Resources](resources.md)）。

### ユーザーごとの設定

**Preferences > Assetchel**の**Play Mode Uses AssetDatabase**で設定します。OFFにすると、Playモード中もビルドしたバンドルから読み込み、Playerと同じ経路（ダウンロード、バンドルを開く、閉じる）を通ります。値は`UserSettings/AssetchelUserSettings.asset`に保存され、リポジトリでは共有しません。

### パッケージごとにビルドしたバンドルから読み込む

パッケージの定義で`ReadsBuiltInEditor`をONにすると、そのパッケージは、プロジェクトにアセットがあっても、ビルドしたバンドルから読み込みます。プロジェクトに本体のアセットがあっても、DLC側の読み込みはビルドした状態で確認したい、という場合のための設定です。プロジェクトに取り込んでいないアセット（別のプロジェクトで作成したDLCなど）は、この指定にかかわらず、ビルドしたバンドルから読み込みます。

### 読み込み方法の差し替え

既定では、ライブラリのEditor側が、`AssetLoader.EditorHook`に`AssetchelEditorHook`（ユーザーごとの設定とパッケージの定義に基づいて判断するもの）を設定します。すでに設定されている場合は置き換えません。自動テストなどで読み込み方法を固定する場合は、独自の`IAssetchelEditorHook`を設定します。

```csharp
// Editorのアセンブリ（Editorフォルダーなど）に置く
using Assetchel;
using UnityEditor;

sealed class ReadBuiltDlcHook : IAssetchelEditorHook
{
	public bool UseAssetDatabaseInPlayMode => true;
	public bool ReadsBuilt(string package) => package == "dlc_01";

	[InitializeOnLoadMethod]
	static void Install()
	{
		AssetLoader.EditorHook = new ReadBuiltDlcHook();
	}
}
```

- `EditorHook`と`IAssetchelEditorHook`は、Editorでのみ使えます。Editorのアセンブリに置くか、`#if UNITY_EDITOR`の中で使ってください。
- 初期化のときに設定されていたものを、終了まで使います。初期化の後に差し替えても、次の初期化まで反映されません。
- `null`にすると、Playモード中もAssetDatabaseから読み込み、ビルドしたバンドルから読み込むパッケージは無くなります。

## AssetchelEditor（Playモード外のツール向け）

Editorのツール（ウィンドウ、インポーター、ビルドの前処理など）から、キーを指定して同期で読み込むためのAPIです。`Assetchel.Editor`アセンブリにあります。所有者は受け取らず、参照カウントの対象にもしません。

```csharp
using Assetchel.Editor;
using UnityEngine;

var prefab = AssetchelEditor.Load<GameObject>("Vehicles/Cart");
```

| API | 動作 |
| --- | --- |
| `Load<T>(key)` | キーを指定して読み込みます |
| `Load<T>(AssetRef<T>)` | 参照のキーで読み込みます。キーが見つからなければ、参照のGUIDからキーを調べ直して読み込みます（名前の変更や移動の後） |
| `SetVariant(name, value)` | バリアントを切り替えます。`null`を渡すと指定を解除します |
| `Initialize(setup)` | プロジェクトに無いアセットを読み込むための、読み込み元を渡します |
| `AddPackage(name, source)` | 読み込み元のパッケージを追加します |
| `UnloadAll()` | `AssetchelEditor`が開いたバンドルを閉じ、規則を読み直します。読み込み元はそのまま残します |
| `Shutdown()` | 読み込み元を外し、開いたバンドルを閉じます |
| `OpenBundleCount` | 開いている、ビルドしたバンドルの数（`AssetLoader`がPlayモード外で開いたものも含みます） |

- キーは**規則から検索します**。ビルドしていなくても、規則が適用されてキーを持つアセットは読み込めます。すべてのビルドセットを合わせて検索するため、ビルドセットで分けた同じキーが複数ある場合は、規則のフォルダーの名前の順で先のものを読み込みます。キーが見つからない場合は`AssetKeyNotFoundException`、型が一致しない場合は`InvalidOperationException`（ビルドしたバンドルから読み込む場合は`AssetBundleLoadException`）になります。
- プロジェクトに無いアセットと、`ReadsBuiltInEditor`のパッケージのアセットは、`Initialize`で渡した読み込み元にあるビルドしたバンドルから読み込みます。読み込み元は`AssetLoader`と同じ`AssetchelSetup`で渡し、手元の目録（`BuiltinRoot`か`CacheRoot`）が必要です。ダウンロードはしないため、ファイルが手元に無ければ失敗します。
- バリアントは`AssetchelEditor.SetVariant`で指定します。指定していないバリアントについては、バリアントの指定が無いエントリを選びます。
- Playモード中に`Load`を呼び出すと、`InvalidOperationException`になります。Playモード中は`AssetLoader.LoadAsync`を使ってください。Playモードに入るときは、自動的に`Shutdown`します。
- バンドルを閉じると、ビルドしたバンドルから読み込んだアセットも破棄します。
- ビルドの出力先にあるバンドルを開いている場合、ビルドはそれを閉じてから出力を置き換えます。読み込み元の目録は置き換える前のままなので、同じ場所にビルドし直した後は`Initialize`を呼び出し直してください。

```csharp
AssetchelEditor.Initialize(new AssetchelSetup
{
	BuiltinRoot = "Build/Assetchel/development",
	Crypto = new GameCrypto(),
});
AssetchelEditor.AddPackage("dlc_01");
var boss = AssetchelEditor.Load<GameObject>("Bosses/Dragon");
```

## AssetRefのインスペクター

`AssetRef<T>`と`SceneRef`のフィールド（配列と`List<>`を含む）は、専用のインスペクターで表示します。

- アセットをドラッグすると、規則から求めたキーとGUIDの両方を書き込みます。規則の索引を作れない場合は、キーを求められないため値を変えず、コンソールにエラーを出力します。
- 右側の**▾**から、公開エントリをキーで検索して選択できます。キーは`/`の区切りで階層表示します。`AssetchelEditor.Initialize`で読み込み元を渡している場合は、その目録の公開エントリも候補に表示し、プロジェクトに無いものは`キー (built: パッケージ)`の形式で表示します。
- Resourcesから読むものは、候補に`(resources)`と表示します。
- 候補には、フィールドの型に合うものだけを表示します。`AssetRef<Sprite>`の場合は、Spriteとして取り込んだテクスチャ（主アセットがTexture2Dで、サブアセットにSpriteがあるもの）も表示します。ビルドした目録にしか無いものは型名しか分からないため、Texture2Dのものをすべて表示します。

次の場合は、警告またはエラーを表示します。

| 警告・エラー | 状況 |
| --- | --- |
| Assetchel index error | 規則の誤り（同じビルドセットでのキーの重複など）によって、規則の索引を作れません。値が空のフィールドにも表示します。直すまで、ドラッグしても値は変わりません |
| Not a public entry | キーを付ける規則が適用されていないアセットが設定されています。実行時には読み込めません |
| The key changed | 名前の変更や移動によって、キーが変わりました。**Fix**を押すと、GUIDからキーを設定し直します |
| Key not found | GUIDが無く、そのキーがプロジェクトにも、ビルドした目録にもありません |
| Not a Resources entry | `[AssetchelResources]`を付けたフィールドに、Resources以外のアセットが設定されています（[Resources](resources.md#assetrefとインスペクター)） |

規則の索引は、プロジェクトのアセットが変わると作り直します。

## 実行中の状態

Playモード中は、Hierarchyの`DontDestroyOnLoad`に`RuntimeAssetchel`が置かれます（初めてアセットを読み込んだとき）。そのインスペクターで、追加済みのパッケージ、開いているバンドルと閉じるのを待っているバンドル、ダウンロード中のファイル、読み込み済みのアセット、所有者ごとの読み込みを確認できます。表示は読み取り専用です。

## 配置の一覧

どのアセットがどの規則によって、どのバンドルとパッケージに入るかは、**Window/Assetchel/Layout**で、ビルドせずに確認できます（[ビルド](build.md#配置の一覧)）。
