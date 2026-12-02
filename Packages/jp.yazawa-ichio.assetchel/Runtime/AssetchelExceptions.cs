using System;
using System.Collections.Generic;

namespace Assetchel
{
	/// <summary>キーが目録に無い。</summary>
	public sealed class AssetKeyNotFoundException : Exception
	{
		public AssetKeyNotFoundException(string key)
			: base("Key not found in the catalog: " + key)
		{
			Key = key;
		}

		public string Key { get; }
	}

	/// <summary>読み込み時の取得を許さない設定で、必要なバンドルが手元に無い。</summary>
	public sealed class AssetNotDownloadedException : Exception
	{
		public AssetNotDownloadedException(string key, IReadOnlyList<string> bundles, long bytes)
			: base($"Not downloaded: {key} ({bundles.Count} bundles / {bytes} bytes)")
		{
			Key = key;
			Bundles = bundles;
			Bytes = bytes;
		}

		public string Key { get; }

		/// <summary>手元に無かったバンドルの名前。</summary>
		public IReadOnlyList<string> Bundles { get; }

		/// <summary>取るのに要る合計の大きさ。</summary>
		public long Bytes { get; }
	}

	/// <summary>バンドルの取得か、開く処理に失敗した。</summary>
	public sealed class AssetBundleLoadException : Exception
	{
		public AssetBundleLoadException(string bundle, string message)
			: base($"{message}: {bundle}")
		{
			Bundle = bundle;
		}

		public string Bundle { get; }
	}

	/// <summary>Resources の一覧にあるキーだが、Resources から読めなかった（一覧が古い、型が合わないなど）。</summary>
	public sealed class AssetchelResourceMissingException : Exception
	{
		public AssetchelResourceMissingException(string key, string path, Type type)
			: base($"Cannot load from Resources ({type.Name}): {key} -> {path}")
		{
			Key = key;
			Path = path;
		}

		public string Key { get; }

		/// <summary>Resources からのパス。</summary>
		public string Path { get; }
	}
}