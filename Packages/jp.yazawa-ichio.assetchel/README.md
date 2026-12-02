# Assetchel

AssetBundleをフォルダーごとの規則に従ってビルドし、キーを指定して読み込むためのUnityライブラリです。Unity 6000.3以降に対応しています。

読み込むときは、必ず所有者（GameObject、Component、`AssetScope`のいずれか）を渡します。所有者が破棄されると、そのアセットが使っていたバンドルは自動的に解放されます。どの規則にも当たらない依存アセットはライブラリが自動のバンドルにまとめるため、Unityが同じアセットを複数のバンドルへ暗黙に複製することはありません。

## 主な機能

- フォルダーに規則を置いてビルドできます。バンドルのまとめ方、キーの付け方、ビルドセット（開発用・本番用・体験版など）、所属するパッケージを規則ごとに指定します。
- バリアント（ローカライズなど）に対応しています。同じキーでも、`SetVariant`で指定した値に合うアセットを読み込みます。
- パッケージとDLCに対応しています。目録をパッケージ単位に分け、実行中に追加・削除できます。
- 手元に無いファイルは、読み込みの途中でダウンロードします。一括ダウンロード、優先度、再試行、エラー時の問い合わせに対応しています。
- 更新の有無はバージョンファイル1つで確認し、変わったバンドルだけを取得し直します。出力は1つのフォルダーで、世代を重ねて残し、古い世代や不具合のある世代を消せます。
- 暗号化（AES-CTRの実装を同梱）と、Unityのアセットではない生データの読み込みに対応しています。
- 起動直後の画面など、バンドルを用意する前に使うものは、同じキーと`AssetRef`のままResourcesから読み込めます。Resourcesだけで作ることもできます。
- Editorでは、プロジェクトのアセットをAssetDatabaseから読み込むか、ビルドしたバンドルから読み込むかを選べます。

## 導入

Package Managerの**Install package from git URL**に、次のURLを入力します。

```text
https://github.com/yazawa-ichio/Assetchel.git?path=Packages/jp.yazawa-ichio.assetchel
```

依存するScriptable Build Pipeline（`com.unity.scriptablebuildpipeline` 4.0.0）は、Package Managerが自動的に取得します。

| アセンブリ | 内容 |
| --- | --- |
| `Assetchel` | 実行時の機能（`AssetLoader`、`AssetRef<T>`、暗号化など）。名前空間は`Assetchel`、ログは`Assetchel.Logger` |
| `Assetchel.Editor` | 設定、規則、ビルド、`AssetchelEditor`、インスペクター。名前空間は`Assetchel.Editor` |
| `Assetchel.Graph` | 読み込んだアセットの中身によって、次に読み込むキーが決まる場合の読み込み（`AssetGraph`）。名前空間は`Assetchel.Graph` |

アセンブリ定義（asmdef）から使う場合は、使用するアセンブリへの参照を追加してください。

## 使い方の例

1. **Assets/Create/Assetchel/Settings**で設定アセットを作成します。
2. 設定の`Rules`に読み込みたいアセットのフォルダーを追加し、`Key`を`FileName`にします。**Assets/Create/Assetchel/Pack Rule**で作成した規則アセットをフォルダーに置いても、同じように指定できます。
3. Editorのコードからビルドします。ビルド用のメニューは用意していないため、必要に応じてプロジェクト側で作成してください。出力先の既定は`Library/AssetchelBuild/<BuildTarget>/<ビルドセット>`で、`Output`で変更できます。

```csharp
using Assetchel.Editor;
using UnityEditor;

static class BuildMenu
{
	[MenuItem("Tools/Assetchel/Build Development")]
	static void Build()
	{
		var result = AssetchelBuilder.Build("development", new AssetchelBuildOptions { Output = "Build/Assetchel/development" });
		UnityEngine.Debug.Log(result.OutputPath);
	}
}
```

4. 出力フォルダーの中身を、アプリに同梱する場所（例では`Assets/StreamingAssets/Assetchel`）か配信サーバーに配置します。ライブラリが出力をコピーすることはありません。
5. 初期化してから、キーを指定して読み込みます。

```csharp
using System.IO;
using Assetchel;
using UnityEngine;

public sealed class Title : MonoBehaviour
{
	async void Start()
	{
		await AssetLoader.InitializeAsync(new AssetchelSetup
		{
			BuiltinRoot = Path.Combine(Application.streamingAssetsPath, "Assetchel"),
		});
		var logo = await AssetLoader.LoadAsync<Texture2D>("logo", this);
	}
}
```

このComponentが破棄されると、`logo`のバンドルは使用されなくなり、猶予時間（既定は10秒）が過ぎたあとに閉じられます。配信サーバーからダウンロードする場合は、`CacheRoot`と`RemoteBaseUrl`も指定してください。

## ドキュメント

| 章 | 内容 |
| --- | --- |
| [ビルド](Documentation~/build.md) | 設定、規則、パッケージとDLC、バリアント、自動のバンドル、シェーダー、生データ、ビルドの方法、配置の一覧 |
| [読み込み](Documentation~/loading.md) | 初期化と調整値、アセット・インスタンス・シーン・生データの読み込み、所有者と解放、`AssetRef`、バリアントの切り替え、終了、`AssetGraph` |
| [ダウンロード](Documentation~/download.md) | 取得元、事前ダウンロード、優先度と同時実行数、再試行、エラー、照合、ヘッダーと証明書、空き容量 |
| [パッケージと更新](Documentation~/packages-and-updates.md) | パッケージの追加と削除、更新の確認と適用、キャッシュの削除、アプリのバージョンが変わったときの扱い |
| [Resources](Documentation~/resources.md) | Resourcesから読む規則、リソースの一覧、`InitializeResources`、`LoadResource`、バンドルとの違い |
| [暗号化](Documentation~/encryption.md) | `IAssetchelCrypto`、`AesCtrCrypto`、鍵の扱い |
| [Editor](Documentation~/editor.md) | Editorでの読み込み方法、ユーザーごとの設定、`AssetchelEditor`、`AssetRef`のインスペクター |
| [ログ](Documentation~/logging.md) | シンボル、ログレベル、出力先 |
| [目録の形式](Documentation~/catalog-format.md) | 出力ファイルの配置、目録のJSON、ハッシュ、バリアントの選び方 |
| [トラブルシューティング](Documentation~/troubleshooting.md) | 症状ごとの確認箇所 |
