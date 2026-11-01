using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Assetchel.Editor
{
	/// <summary>ビルドが出力のファイル名に入れるハッシュ（SHA-256 の先頭 32 桁）。</summary>
	internal static class AssetchelHash
	{
		public static string OfFile(string path)
		{
			using var sha = SHA256.Create();
			using var stream = File.OpenRead(path);
			return AssetchelMd5.ToHex(sha.ComputeHash(stream), 16);
		}

		public static string OfText(string text)
		{
			using var sha = SHA256.Create();
			return AssetchelMd5.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)), 16);
		}
	}
}