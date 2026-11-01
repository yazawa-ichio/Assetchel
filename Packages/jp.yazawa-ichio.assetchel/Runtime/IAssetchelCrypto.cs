using System;
using System.IO;

namespace Assetchel
{
	/// <summary>
	/// 暗号化の口。ビルドでは設定に書いた型名から作るので、引数無しのコンストラクタが要る。
	/// 同じ平文からは同じ暗号文を作ること。変わると、変えていないバンドルも差分の更新で毎回取り直しになる。
	/// </summary>
	public interface IAssetchelCrypto
	{
		/// <summary>暗号化して書く。<paramref name="source"/> は先頭から読めて、位置を戻せる。</summary>
		void Encrypt(Stream source, Stream destination);

		/// <summary>
		/// 読みながら復号するストリームを返す。位置を戻せること（バンドルは好きな位置を読みに行く）。
		/// 返したストリームは <paramref name="encrypted"/> も一緒に破棄する。
		/// </summary>
		Stream OpenRead(Stream encrypted);
	}

	/// <summary>AES-CTR の実装。ビルドで使うには、鍵を渡す引数無しのコンストラクタを派生側に置く。</summary>
	public class AesCtrCrypto : IAssetchelCrypto
	{
		readonly byte[] m_KeyBytes;

		/// <summary>鍵を展開した暗号化の器を、開くたびに作らず使い回す。</summary>
		readonly AesCtrKey m_Key;

		/// <param name="key">16 / 24 / 32 バイト。</param>
		public AesCtrCrypto(byte[] key)
		{
			m_KeyBytes = key ?? throw new ArgumentNullException(nameof(key));
			m_Key = new AesCtrKey(key);
		}

		public void Encrypt(Stream source, Stream destination)
		{
			AesCtrStream.Encrypt(source, destination, m_KeyBytes);
		}

		public Stream OpenRead(Stream encrypted)
		{
			return new AesCtrStream(encrypted, m_Key);
		}
	}
}