# Resources

規則の`Storage`を`Resources`にすると、そのアセットはバンドルに入れず、Playerの`Resources`から読み込みます。キーの指定方法、`AssetRef<T>`、所有者の渡し方は、バンドルのアセットと同じです。

次のような場面のための機能です。

- 起動直後のエラーダイアログ、タイトル、ローディング画面のように、目録やバンドルを用意する前、または用意できなかったときに使うもの
- バンドルのビルドや配信をしない、小さなゲーム

Resourcesの中身は、アプリを更新しなければ変わりません。ダウンロード、更新の確認と適用、キャッシュの削除の対象にはなりません。また、UnityはResourcesに多くのものを置くと起動が遅くなるとして、使う量を抑えることを勧めています（このライブラリでは計測していません）。必要なものだけに使ってください。

## 規則

規則の`Storage`を`Resources`にします。対象は、パスに`Resources`フォルダーを含むアセットだけです。

```text
Assets/Boot/                       ← 規則を置くフォルダー（Storage = Resources、Key = FileName）
  Resources/
    boot_logo.png                  キーは boot_logo
    BootDialog.prefab              キーは BootDialog
    ja/boot_message.txt            キーは boot_message（locale=ja）
    en/boot_message.txt            キーは boot_message（locale=en）
```

- キーの付け方（`Key`）、`Patterns`、`IgnoreExtensions`、バリアントの判別は、バンドルの規則と同じです。
- `Grouping`は`Folder`、`BuildSets`は空、`Package`は`base`、`Encryption`は`Default`のままにします。`Key`は`None`にできません。それ以外の値を指定すると、ビルドに失敗します。Resourcesの中身はどのビルドセットのPlayerにも入るため、ビルドセットで分けることはできません。
- 規則で対象から外しても、`Resources`フォルダーの中にあるものはPlayerに入ります。容量は減りません。

次の場合は、ビルドに失敗します。

| 状況 | メッセージ |
| --- | --- |
| `Resources`フォルダーの外のアセットに当たった | `Not in a Resources folder` |
| `Resources`フォルダーが入れ子になっている（どちらのパスで読めるかを決められないため） | `Nested Resources folders are not supported` |
| シーンに当たった | `Scenes cannot be loaded from Resources` |
| Resourcesからのパスと型が同じアセットが、ほかの`Resources`フォルダーにある | `Resources path conflict` |
| Resourcesからのパスが`assetchel_resources`のアセットがある（規則が当たっていなくても。ライブラリが使います） | `is reserved by Assetchel` |
| バンドルのエントリ・生データのキーと重なる（すべてのビルドセットと照らし合わせます） | `Key conflicts with another package` |

Resourcesからのパスは、`Resources`フォルダーより下のパスから拡張子を除いたものです（上の例では`ja/boot_message`）。すべての`Resources`フォルダーは1つの名前空間になり、拡張子も付かないため、同じパスのものがあると、どれが読まれるかが決まりません。

### Playerとバンドルの両方に入るもの

バンドルはPlayerの中のアセットを参照できません。そのため、次の場合は同じアセットがPlayerとバンドルの両方に入ります。ビルドは失敗させず、警告を出します（**Window/Assetchel/Layout**の上部にも表示します）。

| 状況 | 警告 |
| --- | --- |
| バンドルの規則が、`Resources`フォルダーの中のアセットに当たった | `is in a Resources folder and is also put in the bundle` |
| バンドルのアセットが、`Resources`フォルダーの中のアセットに依存している | `is in a Resources folder and is used by the bundle` |
| Resourcesのアセットが、バンドルのアセットに依存している | `is used by the Resources asset` |

## リソースの一覧

実行時は、キーからResourcesのパスを引くために一覧を使います。

- Playerのビルドの前に、規則から`Assets/AssetchelGenerated/Resources/assetchel_resources.json`を作り、ビルドの後に消します。ビルドが途中で止まって残った場合は、次のビルドの前とEditorの起動時に消します。このフォルダーには、ほかのものを置かないでください。`.gitignore`に`/Assets/AssetchelGenerated/`と`/Assets/AssetchelGenerated.meta`を加えておくことを勧めます。
- Resourcesの規則が1つも無い場合は、一覧を作りません。実行時は、Resourcesのキーが無いものとして動きます。
- Editorでは一覧のファイルを使わず、規則から求めます。Resourcesだけで作るゲームでも、Playモードの前にビルドは要りません。Playモードの外で`InitializeResources`を呼び出した後に規則を変えた場合は、スクリプトを再読み込みするか、Playモードを終了するまで反映されません。
- 規則に誤りがあると、Playerのビルドは失敗します（`Assetchel: cannot make the Resources list`）。

形式は[目録の形式](catalog-format.md#リソースの一覧)を参照してください。

## 初期化

```csharp
using Assetchel;
using UnityEngine;

public sealed class Boot : MonoBehaviour
{
	[SerializeField, AssetchelResources] AssetRef<GameObject> m_ErrorDialog;

	async void Start()
	{
		AssetLoader.SetVariant("locale", "ja");
		AssetLoader.InitializeResources();
		try
		{
			await AssetLoader.InitializeAsync(new AssetchelSetup { /* ... */ });
		}
		catch (System.Exception)
		{
			// バンドルの初期化に失敗しても、Resourcesのものは読める
			await AssetLoader.InstantiateAsync(m_ErrorDialog, transform);
		}
	}
}
```

| API | 動作 |
| --- | --- |
| `InitializeResources()` | 一覧を読み込み、Resourcesのキーを読み込めるようにします。同期で、ファイルの読み書きも通信もしません。2回目以降は何もしません |
| `IsResourcesInitialized` | `InitializeResources`が済んでいるかどうか |
| `IsResourceKey(key)` | Resourcesから読むキーかどうか。バリアントは見ません |

- `InitializeAsync`と`Initialize`も、最初に`InitializeResources`を呼び出します。呼び出していなければ、ここで初期化されます。
- バンドルの初期化に失敗しても、`Shutdown`しても、Resourcesのキーは読めます。Resources側は、アプリの終了時と、EditorのPlayモードの終了時に止まります。
- Resourcesだけで作るゲームは、`InitializeResources`だけを呼び出し、`InitializeAsync`は呼び出しません。この状態でバンドルのキーを渡すと、`AssetKeyNotFoundException`になります。
- 初期化の前に読み込むと、`InvalidOperationException`になります。
- バリアント（`SetVariant`）は、初期化の前でも設定できます（[読み込み](loading.md#バリアントの切り替え)）。

## 読み込み

`LoadAsync`、`TryCacheLoadAsync`、`PreloadAsync`、`PreloadScopeAsync`、`InstantiateAsync`、`AssetGraph`は、Resourcesのキーもそのまま受け付けます。キーは、まずResourcesの一覧から、次にバンドルの目録から探します。

```csharp
var logo = await AssetLoader.LoadAsync<Texture2D>("boot_logo", this);

// Resourcesのキーに限り、その場で読み込める
var message = AssetLoader.LoadResource<TextAsset>("boot_message", this);
```

| API | 動作 |
| --- | --- |
| `LoadResource<T>(key, owner)` | Resourcesのキーを、その場で読み込みます（`Resources.Load`）。`AssetRef<T>`を渡す多重定義もあります。バンドルのキーを渡すと`InvalidOperationException`、どこにも無いキーは`AssetKeyNotFoundException`になります |

バンドルのアセットとは、次の点が異なります。

- 参照カウントの対象にしません。所有者は必ず渡しますが、使われるのは、読み込みの途中で所有者が破棄されたかどうかの確認だけです。解放は、`Resources.UnloadUnusedAssets`などに任せます。
- `LoadAsync`は、`Resources.LoadAsync`が終わったフレームで完了します。読み込み済みであっても、すぐに完了するとは限りません。Playモードの外では、その場で読み込み、完了済みの`ValueTask`を返します。
- Unityの読み込みは途中で止められないため、取り消し（`Cancellation`）と所有者の破棄は、読み込みが終わってから反映します（`OperationCanceledException`）。
- `AssetLoadOptions`のうち、使うのは`Cancellation`と`Instantiation`だけです。
- `IsDownloaded`は、常に`true`を返します。
- `LoadSceneAsync`、`LoadRawAsync`、`GetRawPathAsync`には使えません。
- 一覧にあるのに読み込めなかった場合（一覧が古い、型が合わないなど）は、`AssetchelResourceMissingException`になり、`Error`に`LoadAsset`のエラーを通知します。
- `Packages`、`RemovePackage`、`CheckUpdateAsync`、`CleanCache`などの、パッケージを扱うAPIには現れません。

実行時に追加するパッケージの目録に、Resourcesと同じキーがあると、追加に失敗します（`Key conflicts with a Resources key`）。

## AssetRefとインスペクター

Resourcesのアセットも、`AssetRef<T>`で参照します。インスペクターでは、ドラッグや候補からの選択で指定でき、候補には`(resources)`と表示します。

バンドルを用意する前に読み込むフィールドには、`[AssetchelResources]`を付けます。Resources以外のアセットを指定すると、インスペクターが警告します。実行時の読み込みには影響しません。

```csharp
[SerializeField, AssetchelResources] AssetRef<TextAsset> m_ErrorText;
```
