# ビルド

Editorでは、設定アセットと規則に従ってバンドルをビルドし、パッケージごとの目録を書き出します。ビルドにはScriptable Build Pipelineを使い、全パッケージを1回でビルドしてから、目録だけをパッケージごとに分けます。同じ入力からは同じ出力が得られるため、変更していないバンドルは、ファイル名もハッシュも変わりません。

## 設定（AssetchelSettings）

**Assets/Create/Assetchel/Settings**で作成し、プロジェクトに1つ置きます。複数ある場合は、最初に見つかったものを使います。

| 項目 | 内容 | 既定 |
| --- | --- | --- |
| `OutputRoot` | 出力先のルート（プロジェクト直下からの相対パス）。この下に、プラットフォームとビルドセットのフォルダーを作ります | `Library/AssetchelBuild` |
| `HistoryCount` | 今の世代のほかに、出力先に残す世代の数。`0`の場合は今の世代だけを残します（[出力と世代](#出力と世代)） | `3` |
| `Compression` | `LZ4` / `LZMA` / `Uncompressed` | `LZ4` |
| `BuildSets` | ビルドセットの名前。規則ごとに、どのビルドセットに含めるかを選びます | `development`、`release`、`demo` |
| `Variants` | バリアント | 無し |
| `AutoBundle` | キーを持たない依存アセットのまとめ方 | `Individual` |
| `ShaderBundle` | 依存するシェーダーを、シェーダーのバンドルに集めるかどうか | ON |
| `ShaderGroups` | シェーダーのバンドルの分け方 | 無し |
| `BuiltinShaders` | 組み込みシェーダーを1つのバンドルに集めるかどうか | ON |
| `Encrypt` | 規則で指定しない場合に暗号化するかどうか | OFF |
| `Crypto` | 暗号化の型（`IAssetchelCrypto`を実装した型のアセンブリ修飾名） | 無し |
| `Raws` | `Assets`の外に置く生データの規則 | 無し |
| `Rules` | フォルダーと規則の組 | 無し |
| `IgnoreExtensions` | どの規則でも対象から除外する拡張子 | `.lighting` |
| `Packages` | パッケージの定義 | `base`のみ |

`Library`はUnityによって削除されることがあるため、配信に使う出力は、ビルド関数の引数で別の場所に出力してください（[ビルドの方法](#ビルドの方法)）。

## 規則

規則は、フォルダー内のどのアセットを、どのようにまとめ、どのキーで読み込めるようにするかを決めるものです。規則が適用され、キーを持つアセットだけが公開エントリになり、キーを指定して読み込めます。

規則は、次の2か所に書けます。

- 設定の`Rules`に書けます。`Folder`にフォルダーをドラッグし、`Rule`に内容を記述します。フォルダーはアセットの参照として保持するため、フォルダーを移動しても参照は切れません。
- フォルダーに置く規則アセットにも書けます。**Assets/Create/Assetchel/Pack Rule**で作成したアセットを対象のフォルダーに置くと、そのフォルダーとその下のフォルダーに適用されます。

1つのアセットに複数の規則が当てはまる場合は、アセットに近いフォルダーの規則だけが適用されます。近い規則の`Patterns`に一致しなければ、そのアセットは上位のフォルダーの規則でも対象になりません。同じフォルダーに設定の規則と規則アセットの両方がある場合は、ビルドに失敗します。

| 項目 | 内容 | 既定 |
| --- | --- | --- |
| `Patterns` | 対象にするパスの正規表現（1行に1つ）。規則のフォルダーからの相対パス（区切りは`/`、拡張子付き）と照らし合わせ、いずれかに一致すれば対象になります。空の場合はすべてが対象です | 空 |
| `IgnoreExtensions` | 対象から除外する拡張子（`.png`の形式）。設定の`IgnoreExtensions`と両方が適用されます | 空 |
| `Storage` | `Bundle`（バンドルに入れる） / `Resources`（Playerの`Resources`から読む。[Resources](resources.md)） | `Bundle` |
| `Grouping` | まとめ方 | `Folder` |
| `Key` | キーの付け方 | `None` |
| `CustomKeyRule` | `Key`が`Custom`の場合に使う型（アセンブリ修飾名） | 無し |
| `BuildSets` | 含めるビルドセット。空の場合はすべてのビルドセットに含めます | 空 |
| `Package` | 所属するパッケージ | `base` |
| `Encryption` | `Default`（設定の`Encrypt`に従う） / `On` / `Off` | `Default` |

- `Patterns`は大文字と小文字を区別します。区別しない場合は`(?i)`を記述します。正しくない行があると、その行を示してビルドに失敗します。`IgnoreExtensions`は大文字と小文字を区別しません。
- フォルダー、パスに`/Editor/`を含むもの、`.cs` `.asmdef` `.asmref` `.dll` `.rsp`、設定アセットと規則アセットは、規則に関係なく対象になりません。

### まとめ方（Grouping）

| 値 | バンドル |
| --- | --- |
| `Folder` | 規則のフォルダー全体で1つ |
| `Subfolder` | 直下のフォルダーごとに1つ。直下に置いたアセットは、規則のフォルダーの分としてまとめます |
| `Asset` | アセットごとに1つ |

バンドル名は、元のパス（フォルダーまたはアセットのパス）を小文字にし、英数字以外を`_`に置き換えたものです。`Subfolder`の場合は`<フォルダー>__<直下のフォルダー>`になります。シーンは、まとめ方に関係なく、同じ名前の末尾に`__scenes`を付けた、シーンだけのバンドルに分けます。異なる元のパスが同じ名前になった場合（日本語の部分だけが異なるフォルダー名など）は、ビルドに失敗します。異なる規則のアセットが同じバンドルになる場合（`Grouping`が`Asset`の規則の`Items/Sword.prefab`と、`Items/Sword`フォルダーに置いた別の規則のアセットなど）も、パッケージと暗号化の指定を決められないため、ビルドに失敗します。

### キー（Key）

| 値 | キー |
| --- | --- |
| `None` | 付けません。バンドルには含まれますが、キーでは読み込めません |
| `FileName` | 拡張子を除いたファイル名 |
| `RelativePath` | 規則のフォルダーからの相対パス。区切りは`/`で、拡張子は除きます |
| `Custom` | `IAssetchelKeyRule`を実装した型が決めます |

次の場合は、ビルドに失敗します。実行時にパッケージを追加するときの検査と同じ基準です。

- 同じパッケージの中で、エントリどうし、または生データどうしのキーとバリアントの組み合わせが同じ場合
- 別のパッケージのエントリまたは生データと、キーが同じ場合（バリアントが異なっていても失敗します）

Resourcesから読むエントリ（[Resources](resources.md)）は、すべてのビルドセットに含めて検査します。

検査はビルドセットごとに行います。規則の`BuildSets`で別々のビルドセットに分けていれば、同じキーを使えます。同じパッケージの中のエントリと生データは別々に検索するため、同じキーを持てます。

```csharp
using Assetchel.Editor;

// 引数の無いコンストラクタが必要。CustomKeyRuleには、この型のアセンブリ修飾名を書く。
public sealed class LowerCaseKeyRule : IAssetchelKeyRule
{
	// assetPathは、バリアントの指定を取り除く前のパス。nullを返したアセットはキーを持たない。
	public string GetKey(string assetPath, string ruleFolder)
	{
		return System.IO.Path.GetFileNameWithoutExtension(assetPath).ToLowerInvariant();
	}
}
```

## パッケージとDLC

パッケージは、目録とそのバンドルを分ける単位です。後から追加するDLCや追加の章は、別のパッケージにします。ビルドは常に全体に対して行い、ビルドの後で各バンドルをパッケージに割り当てます。

| 項目 | 内容 |
| --- | --- |
| `Name` | パッケージ名。空の場合や重複がある場合は、ビルドに失敗します |
| `DependsOn` | 依存するパッケージ。存在しない名前や循環がある場合は、ビルドに失敗します |
| `Crypto` | このパッケージの暗号化の型。空の場合は設定の`Crypto`を使います |
| `ReadsBuiltInEditor` | Editorでも、このパッケージはビルドしたバンドルから読み込みます（[Editor](editor.md)） |

割り当ての規則は次のとおりです。

- 規則でまとめたバンドルは、その規則の`Package`に割り当てます。
- 自動のバンドルとシェーダーのバンドルは、それを使う規則のバンドルが属するパッケージのうち、ほかのすべてのパッケージから依存されているものに割り当てます（`base`と`dlc_01`から使われる場合は`base`）。そのようなパッケージが無い場合は、ビルドに失敗します。どちらかのパッケージに規則で配置するか、依存関係を追加してください。
- あるパッケージのバンドルが、依存していないパッケージのバンドルに依存している場合は、ビルドに失敗します。

DLCを追加するときも、全体をビルドし直します。変更していない本体のバンドルは名前もハッシュも変わらないため、配信済みの本体をダウンロードし直させずに済みます。

## バリアント（Variants）

ローカライズや品質のように、同じキーのまま内容を切り替えるための仕組みです。

| 項目 | 内容 |
| --- | --- |
| `Name` | バリアントの名前（例: `locale`） |
| `Values` | 値（例: `ja`、`en`） |
| `Detection` | `FolderName`（規則のフォルダーより下のフォルダー名を値とします。例: `Localized`に規則を置いた場合の`Localized/ja/greeting.txt`） / `Suffix`（ファイル名の末尾の`@値`を値とします。例: `greeting@ja.txt`） |

判別したバリアントの指定は、キーから取り除きます。上の例は、どちらもキーが`greeting`、バリアントの指定が`locale=ja`のエントリになります。実行時は`AssetLoader.SetVariant("locale", "ja")`で選択します（[読み込み](loading.md#バリアントの切り替え)）。選び方は[目録の形式](catalog-format.md#バリアントの選び方)を参照してください。

## 自動のバンドル

規則が適用されない依存アセット（キーを持たず、Unityの参照でつながっているだけのアセット）は、ライブラリが自動のバンドルにまとめます。すべての依存アセットがちょうど1つのバンドルに属するため、Unityが暗黙に複製する余地はありません。対象は`Assets/`と`Packages/`の下にあるアセットです。

| `AutoBundle` | まとめ方 | バンドル名 |
| --- | --- | --- |
| `Individual` | 依存アセットごとに1つ | `auto_<GUID>` |
| `Folder` | 依存アセットが置かれているフォルダーごとに1つ | `auto_<フォルダー>` |
| `Single` | すべてを1つ | `auto_shared` |

自動のバンドルはキーを持ちません。暗号化するかどうかは、設定の`Encrypt`に従います。

## シェーダーのバンドル

`ShaderBundle`がONの場合は、依存するシェーダーを、自動のバンドルではなく`shaders`に集めます。

- `ShaderGroups`でフォルダーを指定すると、その下のシェーダーは`shaders_<名前>`に入ります。`Name`が空の場合は、フォルダーのパスから名前を作ります。フォルダーが重なる場合は、深い方を使います。これは、1つのシェーダーを修正したときに、ビルドし直しとダウンロードし直しが発生する範囲を狭めるための機能です。
- `.shader`のソースに書かれた`Fallback`・`UsePass`・`Dependency`の名前でつながったシェーダーは、同じバンドルにまとめます。つながったシェーダーが複数の分け方にまたがる場合は、バンドル名の順で最初のバンドルにまとめ、その旨をコンソールに出力します。

`BuiltinShaders`がONの場合は、組み込みシェーダー（Unityに含まれているシェーダー）を`builtin_shaders`に集めます。集めない場合は、組み込みシェーダーを使うバンドルごとに複製されます。この処理は、Scriptable Build Pipelineのタスク（`CreateBuiltInBundle`と`UpdateBundleObjectLayout`）を、ビルドのタスクの並びに追加して行います。

## 生データ（Raws）

動画や独自形式のデータのように、Unityのアセットとして扱わないファイルを、`Assets`の外のフォルダーからそのまま配信します。

| 項目 | 内容 | 既定 |
| --- | --- | --- |
| `Folder` | プロジェクト直下からの相対パス | 無し |
| `Key` | `FileName`または`RelativePath` | `FileName` |
| `BuildSets` | 含めるビルドセット。空の場合はすべてのビルドセットに含めます | 空 |
| `Package` | 所属するパッケージ | `base` |
| `Encryption` | `Default` / `On` / `Off` | `Default` |

フォルダーの下にあるすべてのファイルが対象です。ただし、`.meta`と、`.gitkeep`や`.DS_Store`のように名前が`.`で始まるファイルは除きます。生データはキーで読み込むため、`Key`が`None`の場合はビルドに失敗します。バリアントの指定も、アセットと同じ方法で判別します。実行時は`LoadRawAsync`と`GetRawPathAsync`で読み込みます（[読み込み](loading.md#生データ)）。

## ビルドの方法

ビルドはコードから実行します。メニューは用意していないため、必要に応じてプロジェクト側で作成してください。

```csharp
using Assetchel.Editor;
using UnityEditor;

static class AssetchelMenu
{
	[MenuItem("Tools/Assetchel/Build All Sets")]
	static void BuildAll()
	{
		AssetchelBuilder.BuildAll();
	}

	[MenuItem("Tools/Assetchel/Build Release")]
	static void BuildRelease()
	{
		var result = AssetchelBuilder.Build("release", new AssetchelBuildOptions { Output = "Build/Assetchel/release" });
		UnityEngine.Debug.Log($"{result.BuildId}: {result.BundleCount} bundles, changed {string.Join(", ", result.ChangedFiles)}");
	}
}
```

| API | 動作 |
| --- | --- |
| `AssetchelBuilder.BuildAll()` | 設定のすべてのビルドセットを、現在のビルドターゲットでビルドします |
| `AssetchelBuilder.Build(set, options)` | 1つのビルドセットを、現在のビルドターゲットでビルドします |
| `AssetchelBuilder.Build(settings, set, target, options)` | 設定とビルドターゲットを指定してビルドします |
| `AssetchelBuilder.OutputFor(settings, set, target)` | 既定の出力先を返します |
| `AssetchelBuilder.ReadBuilds(output)` | 出力先に残している世代を、古い順に返します |
| `AssetchelBuilder.RemoveBuild(output, id)` | 世代を消します（[世代を消す](#世代を消す)） |
| `AssetchelBuilder.Compact(output, historyCount)` | 今の世代のほかに`historyCount`個を残し、それより古い世代を消します |
| `AssetchelBuilder.ExportCurrent(output, destination)` | 今の世代のファイルだけを、同梱の置き場に写します（[同梱する](#同梱する)） |

`AssetchelBuildOptions`を使うと、ビルドごとに設定を上書きできます。指定しなかった項目は設定に従います。

| 項目 | 内容 |
| --- | --- |
| `Output` | 出力先（絶対パス、またはプロジェクト直下からの相対パス）。末尾の区切り（`/`）の有無は問いません。`null`の場合は`OutputFor`が返す場所 |
| `HistoryCount` | 今の世代のほかに残す世代の数 |

結果の`AssetchelBuildResult`には、`Set`、`OutputPath`、`BundleCount`、`TotalBytes`、`Seconds`、`Packages`、`BuildId`（この世代の名前）、`ChangedFiles`（置く前の出力に無かったファイルと、中身の変わった`.version`の名前）が入ります。設定が無い場合、存在しないビルドセットを指定した場合、ビルドセットに対象が1つも無い場合、Scriptable Build Pipelineが失敗した場合は、例外を投げて停止します。途中で失敗した場合も、出力先は変わりません（[出力と世代](#出力と世代)）。

### ビルドタスクの組み替え

`AssetchelBuilder.ConfiguringTasks`に処理を登録すると、ビルドの前に、タスクの並び（Scriptable Build Pipelineのタスク）を組み替えられます。登録した処理は、既定の組み替え（組み込みシェーダーを集める処理）の後に、登録した順に呼び出されます。

```csharp
using Assetchel.Editor;
using UnityEditor;
using UnityEditor.Build.Pipeline.Tasks;

static class RemoveBuiltinShaderTask
{
	[InitializeOnLoadMethod]
	static void Register()
	{
		AssetchelBuilder.ConfiguringTasks += tasks =>
		{
			if (tasks.Set == "development")
			{
				tasks.Tasks.RemoveAll(task => task is CreateBuiltInBundle);
			}
		};
	}
}
```

`AssetchelBuildTasks`は、`Settings`、`Set`、`Target`、`Tasks`（タスクの並びそのもの）を持ちます。`InsertBefore<T>(task)` / `InsertAfter<T>(task)`は、型`T`のタスクの前または後にタスクを追加します。`T`のタスクが無い場合は、例外を投げます。追加したタスクが新しいバンドルを作った場合、そのバンドルは自動のバンドルとして扱います。

## 出力と世代

出力ファイルの配置と形式は、[目録の形式](catalog-format.md)を参照してください。

出力先は1つのフォルダーで、ビルドするたびに世代を1つ足します。名前にハッシュを含むファイルは、名前が同じであれば中身も同じなので、前の世代のファイルと並べて置けます。前の世代のファイルは、その世代を残している間は消しません。そのため、出力先をそのままgitで管理したり、配信サーバーに置いたりできます。

ビルドでは、まず`Temp/AssetchelBuilding`に書き出します。すべて書き終えてから、次の順で出力先に置きます。

1. 出力先に無いファイル（バンドル、目録、生データ）を書き足す
2. 世代の記録（`assetchel_builds.txt`）に、この世代を足す
3. `.version`を書き換える
4. `layout.txt`と`assetchel_files.txt`を書き換える
5. `HistoryCount`を超えた古い世代を消す

各ファイルは`<ファイル名>~partial`に書いてから置き換えるため、書きかけのファイルは出力先に残りません。前の世代と同じファイルには触れないため、ほかのプロセス（ローカルのサーバーなど）が開いていても止まりません。置く途中で失敗した場合は、書き足したファイルを消し、書き換えたファイルを元に戻します。

古い世代を消すときは、その世代の目録が指していて、残す世代（と今の`.version`）の目録が指していないファイルだけを消します。どの世代の目録も指していないファイル（`.gitattributes`やREADMEなど）には触れません。消せなかったファイルは、警告を出して残します。そのファイルは記録から外れるため、後から自動では消えません。必要に応じて手で消してください。

ファイルの書き換え・削除が、ほかのプロセスに開かれているなどで失敗した場合は、待ち時間を0.1秒から倍にしながら最大5回やり直します（合計約3秒）。やり直すたびに警告を出します。

Editorが出力先のバンドルを開いている場合（`AssetchelEditor`や、Playモード外の`AssetLoader`）は、置く前と、世代を消す前にそれを閉じます。閉じたバンドルから読み込んだアセットは破棄されます。

`ChangedFiles`には、置く前の出力に無かったファイルと、中身が変わった`.version`が入ります。配信サーバーへは、これらだけをアップロードすれば足ります。出力先に初めてビルドした場合は、すべてのファイルが入ります。

### 世代を消す

不具合のあるビルドなど、残したくない世代は`AssetchelBuilder.RemoveBuild(output, id)`か、**Window/Assetchel/Builds**で消します。

- 今の世代を消すと、`.version`と`assetchel_files.txt`を一つ前の世代のものに戻します。`layout.txt`は、ビルドしないと作れないため削除します。
- 古い世代を消しても、今の世代は変わりません。
- 残っている世代が1つだけの場合は、消せません（例外を投げます）。
- 消した世代だけが使っていたファイルは、古い世代を減らすときと同じ規則で消します。

**Window/Assetchel/Builds**では、ビルドセットとビルドターゲットを選ぶと、既定の出力先（`OutputFor`）の世代を新しい順に表示します。**Remove**で世代を消し、**Compact**で`HistoryCount`を超えた世代を消し、**Export Current...**で今の世代を書き出します。

### 同梱する

出力先には前の世代のファイルも残るため、同梱の置き場（`StreamingAssets`など）にそのままコピーすると、古いファイルまでアプリに入ります。`AssetchelBuilder.ExportCurrent(output, destination)`は、今の世代のファイル（`.version`、目録、バンドル、生データ）と`assetchel_files.txt`だけを`destination`に写します。前に書き出したもののうち、今の世代に無いファイル（と、その`.meta`）は消します。書き出し先にあるほかのファイルには触れません。

```csharp
[MenuItem("Tools/Assetchel/Export to StreamingAssets")]
static void Export()
{
	var settings = AssetchelSettings.Find();
	var output = AssetchelBuilder.OutputFor(settings, "release", EditorUserBuildSettings.activeBuildTarget);
	AssetchelBuilder.ExportCurrent(output, "Assets/StreamingAssets/Assetchel");
	AssetDatabase.Refresh();
}
```

## 配置の一覧

ビルドせずに、どのアセットがどの規則によって、どのバンドルとパッケージに入るかを一覧で確認できます。

1. **Window/Assetchel/Layout**を開きます。
2. 左上でビルドセットを選び、**Plan**を押します。
3. 右上の欄で、アセット・バンドル・キー・パッケージを絞り込みます。行をダブルクリックすると、Projectウィンドウでそのアセットの場所を示します。

Resourcesから読むアセットは、パッケージを`(resources)`、バンドルを空として表示します。Playerとバンドルの両方に入るアセットがある場合は、その警告も一覧の上に表示します（[Resources](resources.md#playerとバンドルの両方に入るもの)）。

バンドルの依存関係はアセットの依存関係から見積もるため、自動のバンドルのパッケージは、実際にビルドした結果と細部が異なることがあります。パッケージを決められない場合は、その理由を一覧の上に表示します。ビルドした結果は、出力先の`layout.txt`で確認できます。
