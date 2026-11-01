using System.IO;
using System.Security.Cryptography;

namespace Assetchel
{
	/// <summary>生データのハッシュ（MD5、32 桁の 16 進）。ファイル名に入れて版を兼ね、取得したものの照合にも使う。</summary>
	internal static class AssetchelMd5
	{
		const string Digits = "0123456789abcdef";

		public static string OfFile(string path)
		{
			using var md5 = MD5.Create();
			using var stream = File.OpenRead(path);
			var hash = md5.ComputeHash(stream);
			return ToHex(hash, hash.Length);
		}

		/// <summary>先頭の <paramref name="count"/> バイトを小文字の 16 進にする。ビルドのハッシュと表記をそろえるため共有する。</summary>
		public static string ToHex(byte[] bytes, int count)
		{
			var text = new char[count * 2];
			for (var i = 0; i < count; i++)
			{
				text[i * 2] = Digits[bytes[i] >> 4];
				text[i * 2 + 1] = Digits[bytes[i] & 0xF];
			}
			return new string(text);
		}
	}
}