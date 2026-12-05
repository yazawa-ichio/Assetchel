# Assetchel

AssetBundleをフォルダーごとの規則に従ってビルドし、キーを指定して読み込むUnityライブラリ`jp.yazawa-ichio.assetchel`の開発リポジトリです。

使い方は、[パッケージのREADME](Packages/jp.yazawa-ichio.assetchel/README.md)と`Packages/jp.yazawa-ichio.assetchel/Documentation~`を参照してください。

## 開発

Unity **6000.3.20f1**でこのフォルダーを開きます。依存パッケージは、Package Managerが自動的に取得します。

| 場所 | 内容 |
| --- | --- |
| `Packages/jp.yazawa-ichio.assetchel` | 配布するパッケージ |
| `Assets/Testing` | テスト（パッケージには含まれません） |
| `scripts/` | Unityを操作するためのスクリプト |

`scripts/`の各スクリプトはbashで書かれており、Unity CLI（`unity`コマンド）を使用します。`format.sh`は`dotnet format`も使用します。詳しい使い方は、各ファイルの先頭のコメントに記載しています。

| スクリプト | 内容 |
| --- | --- |
| `scripts/test.sh` | テストをバッチモードで実行します |
| `scripts/run.sh` | Editorを一度起動し、引数を持たない静的メソッドを実行します |
| `scripts/open.sh` | このプロジェクトをEditorで開きます |
| `scripts/eval.sh` | 起動中のEditorでC#のコードを評価します |
| `scripts/refresh.sh` | 起動中のEditorに変更を取り込ませ、コンパイルが終わるまで待ち、通ったかどうかを返します |
| `scripts/format.sh` | `.cs`ファイルを`.editorconfig`の規則に従って整形します |

`test.sh`と`run.sh`はEditorを閉じた状態で、`eval.sh`と`refresh.sh`はEditorを開いた状態で使用してください。`eval.sh`と`refresh.sh`は、プロジェクトに入っている`com.unity.pipeline`（1.0.1）を通してEditorと通信します。

## テスト

```bash
scripts/test.sh                 # EditMode
scripts/test.sh playmode        # PlayMode
scripts/test.sh playmode Graph  # テスト名で絞り込む
```

結果は`TestResults/`に保存されます。

テストで使う素材は、テストの実行前に`Assets/Testing/Editor/AssetchelFixture.cs`が生成し、ビルドします。生成物は次の場所に置かれ、いずれもGitの管理対象外です。

| 場所 | 内容 |
| --- | --- |
| `Assets/Testing/Fixture` | 素材、設定、規則 |
| `RawContent` | 生データの素材 |
| `AssetchelBuild` | ビルドの出力 |
| `AssetchelCache` | テストがダウンロードしたファイルの置き場 |

テストはStandaloneWindows64向けにビルドするため、WindowsのEditorで実行してください。

## ライセンス

MIT
