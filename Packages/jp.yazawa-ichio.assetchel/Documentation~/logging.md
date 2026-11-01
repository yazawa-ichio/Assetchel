# ログ

ライブラリのログは、`Assetchel.Logger.Log`（staticクラス）から出力されます。出力するかどうかは、コンパイル時のシンボルと、実行時のログレベル（`Log.Level`）の2つで決まります。

## シンボル

ログを出力するメソッドには`[Conditional]`が付いています。シンボルが定義されていなければ、呼び出しそのものが取り除かれます（引数の評価も行われません）。**シンボルを何も定義しなければ、Errorも含めて、ライブラリのログは一切出力されません。**

| シンボル | 残るログレベル |
| --- | --- |
| `ASSETCHEL_LOG_ALL` | すべて |
| `ASSETCHEL_LOG_TRACE_OR_HIGHER` | Trace、Debug、Info、Warning、Error |
| `ASSETCHEL_LOG_DEBUG_OR_HIGHER` | Debug、Info、Warning、Error |
| `ASSETCHEL_LOG_INFO_OR_HIGHER` | Info、Warning、Error |
| `ASSETCHEL_LOG_WARNING_OR_HIGHER` | Warning、Error |
| `ASSETCHEL_LOG_ERROR_OR_HIGHER` | Error |

シンボルは、呼び出す側（Assetchelのアセンブリ）をコンパイルするときに効くため、**Project Settings > Player > Scripting Define Symbols**に追加してください。プラットフォームごとに変えられます。

エラーは`AssetLoader.Error`にも通知されます。こちらはシンボルに関係なく呼ばれます（[ダウンロード](download.md#errorイベント)）。ビルドの結果（`Assetchel: built ...`）は、この仕組みを通らず、`Debug.Log`で常に出力されます。

## ログレベル

`Log.Level`より詳細なログレベルのログは、実行時に破棄します。

| `LogLevel` | 内容 |
| --- | --- |
| `Off` | 何も出力しません |
| `Error` | 失敗。再試行しないエラー、利用側のコールバックが投げた例外など |
| `Warning` | 再試行するエラー、終了時に残っていた読み込みの一覧など |
| `Info` | 初期化、終了、パッケージの追加・削除・更新、キャッシュの削除 |
| `Debug` | 読み込み、ダウンロード、バンドルを開く・閉じるなど、1つの要求の流れ |
| `Trace` | 参照カウントの増減、待ち行列への出し入れなど、細かい動き |
| `All` | `Trace`と同じ |

`Log.Level`の既定は、シンボル`DEBUG`が定義されていれば`Debug`、定義されていなければ`Warning`です。

```csharp
using Assetchel.Logger;

Log.Level = LogLevel.Info;
```

`Log.IsEnabled(level)`は、そのログレベルのログが出力されるかどうか（`Level`と`Handler`の両方を見て判断します）を返します。

## 出力先

`Log.Handler`は出力先（`ILogOutput`）で、既定はUnityのコンソールに出力する`UnityDebugLogOutput`です。`null`にすると、何も出力されません。

コンソールでは、メッセージの前に`[<Tag>:<ログレベル>]`が付きます。`Log.Tag`の既定は`Assetchel`なので、`[Assetchel:Warning]`のようになります。`Error`はエラー、`Warning`は警告、それ以外は通常のログとして出力されます。`UnityDebugLogOutput(ILogger)`を使うと、出力先となるUnityの`ILogger`を渡せます。

独自の出力先を作るには、`ILogOutput`を実装します。

```csharp
using Assetchel.Logger;
using UnityEngine;

sealed class FileLogOutput : ILogOutput
{
	readonly System.IO.StreamWriter m_Writer;

	public FileLogOutput(string path)
	{
		m_Writer = new System.IO.StreamWriter(path, true) { AutoFlush = true };
	}

	public void Log(LogLevel level, string tag, string message)
	{
		m_Writer.WriteLine($"[{tag}:{level}] {message}");
	}

	public void Log(Object context, LogLevel level, string tag, string message)
	{
		Log(level, tag, message);
	}
}

// Log.Handler = new FileLogOutput(path);
```

## コードの生成

`Runtime/Log/Log.Generated.cs`（ログレベルごとのメソッド）は、`Tools~/generate_logger.py`で生成します。直接編集せず、変更する場合はスクリプトを修正してから実行してください。

```bash
python Tools~/generate_logger.py
```

パッケージのフォルダーで実行すると、`Runtime/Log/Log.Generated.cs`を書き出します。
