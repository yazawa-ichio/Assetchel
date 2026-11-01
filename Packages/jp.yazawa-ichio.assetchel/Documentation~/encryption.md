# 暗号化

バンドルと生データは、ビルド時に暗号化し、実行時に読み込みながら復号できます。暗号化の方式は`IAssetchelCrypto`で差し替えられます。実装の例として、AES-CTRを使う`AesCtrCrypto`を同梱しています。

## IAssetchelCrypto

| メソッド | 呼ばれる場面 | 内容 |
| --- | --- | --- |
| `Encrypt(source, destination)` | ビルド時 | 暗号化して書き込みます。`source`は先頭から読むことができ、位置を戻せます |
| `OpenRead(encrypted)` | 実行時 | 読み込みながら復号するストリームを返します。返すストリームは位置を戻せる必要があります（バンドルは任意の位置を読みに行くため）。返すストリームは、破棄されたときに`encrypted`も一緒に破棄するようにします |

**同じ平文からは、同じ暗号文を作ってください。** ビルドのたびに暗号文が変わると、変更していないバンドルもハッシュが変わり、差分の配信と更新のたびに、毎回ダウンロードし直すことになります。

## 暗号化の対象

| 対象 | 決め方 |
| --- | --- |
| 規則でまとめたバンドル | 規則の`Encryption`。`Default`の場合は設定の`Encrypt` |
| 自動のバンドル、シェーダーのバンドル | 設定の`Encrypt` |
| 生データ | 生データの規則の`Encryption`。`Default`の場合は設定の`Encrypt` |

目録の`Encrypted`に、暗号化したかどうかを記録します。ハッシュとファイルのサイズは、暗号化した後の内容から求めます。

## ビルド時の暗号化の型

ビルド時は、設定に書いた型名から、暗号化の型のインスタンスを作成します。

- 設定の`Crypto`に、`IAssetchelCrypto`を実装した型のアセンブリ修飾名（`Type.AssemblyQualifiedName`）を書きます。
- パッケージの定義の`Crypto`に書くと、そのパッケージだけ別の型を使えます。空の場合は、設定の型を使います。
- 型名からインスタンスを作成するため、引数の無いコンストラクタが必要です。型が見つからない場合は、ビルドに失敗します。

## 実行時に渡す実装

実行時は、型名ではなく、作成したインスタンスを渡します。

| 渡す場所 | 使われるパッケージ |
| --- | --- |
| `AssetchelSetup.Crypto` | 最初のパッケージと、`Crypto`を指定せずに追加したパッケージ |
| `AssetPackageSource.Crypto` | `AddPackageAsync`で追加する、そのパッケージ |

暗号化したファイルを開くときに実装が渡されていなければ、開く処理が失敗します。実装が無い場合や鍵が不正な場合は、ファイルが壊れているのではないため、ダウンロードしたファイルを削除してダウンロードし直すことはしません。暗号化したバンドルは`AssetBundle.LoadFromStreamAsync`で開きます。暗号化した生データは、`LoadRawAsync`ではメモリ上に復号し、`GetRawPathAsync`では一時ファイル（`Application.temporaryCachePath/Assetchel`）に復号します。

`WebMode`では、暗号化したバンドルを開けず、暗号化した生データのパスも返せません。

## AesCtrCrypto

`AesCtrCrypto(byte[] key)`は、AES-CTRで暗号化します。鍵は16 / 24 / 32バイトです。それ以外の長さの鍵を渡すと、作成した時点で`ArgumentException`になります。ビルド時には引数の無いコンストラクタが必要なため、派生型を作成し、その中で鍵を用意します。

```csharp
using Assetchel;

public sealed class GameCrypto : AesCtrCrypto
{
	public GameCrypto()
		: base(GameKey.Get())
	{
	}
}

static class GameKey
{
	// 鍵をどこから得るかはアプリが決める。Editorでビルドするときにも同じ鍵が得られるようにする
	public static byte[] Get() => throw new System.NotImplementedException();
}
```

**鍵をコードに直接書かないでください。** 書いた鍵は、Playerのバイナリに残ります。ライブラリは鍵の保管場所を用意していないため、鍵の取り出し方はアプリ側で決めてください。実行時は作成したインスタンスを渡すだけなので、Playerでは、別の方法で得た鍵から`new AesCtrCrypto(key)`で作成することもできます。

### AesCtrStreamの性質

`AesCtrCrypto`は、内部で`AesCtrStream`を使います。

- ファイルの先頭に8バイトのnonceを平文で置き、その後に暗号文を続けます。nonceは秘密の情報ではありません。
- nonceは、平文のSHA-256から決めます。そのため、同じ平文からは同じ暗号文になり、ビルドし直してもハッシュは変わりません。その代わり、内容が同じファイルは暗号文も同じになります。
- カウンターは、nonce（8バイト）とブロック番号（8バイト、ビッグエンディアン）を並べたものです。任意の位置から復号できるため、位置を戻せます。
- 読み取り専用です。破棄すると、元のストリームも破棄します。
- 暗号文には、改ざんを検出する仕組みはありません。ダウンロードしたファイルを検証するには、照合（[ダウンロード](download.md#照合)の`VerifyCrc`）を使ってください。

`AesCtrStream.Encrypt(source, destination, key)`を使うと、ビルド時と同じ形式で暗号化できます。
