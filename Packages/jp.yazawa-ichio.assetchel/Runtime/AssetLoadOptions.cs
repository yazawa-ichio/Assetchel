using System.Threading;

namespace Assetchel
{
	/// <summary>読み込んだものを、バンドルを閉じるときに破棄するか。</summary>
	public enum AssetUnloadObjects
	{
		/// <summary>全体の既定に従う。</summary>
		Default,

		/// <summary><c>Unload(true)</c>。読み込んだものも破棄する。</summary>
		Destroy,

		/// <summary><c>Unload(false)</c>。読み込んだものはバンドルから切り離されて残る。</summary>
		Keep,
	}

	/// <summary><see cref="AssetUnloadObjects"/> の指定を、依存バンドルにも当てるか。</summary>
	public enum AssetUnloadScope
	{
		/// <summary>全体の既定に従う。</summary>
		Default,

		IncludeDependencies,

		/// <summary>主バンドルだけに当てる。依存バンドルは全体の既定に従う。</summary>
		BundleOnly,
	}

	/// <summary>手元に無いバンドルを、読み込みの途中で取りに行くか。</summary>
	public enum AssetDownloadOnLoad
	{
		/// <summary>全体の既定に従う。</summary>
		Default,

		Allow,

		/// <summary>取りに行かず、<see cref="AssetNotDownloadedException"/> で失敗する。</summary>
		Deny,
	}

	/// <summary><see cref="AssetLoader.InstantiateAsync(string, UnityEngine.Transform, AssetLoadOptions)"/> の生成のしかた。</summary>
	public enum AssetInstantiation
	{
		/// <summary><c>Object.Instantiate</c>。<c>Awake</c> と <c>OnEnable</c> は生成の中で走る。</summary>
		Instantiate,

		/// <summary><c>Object.InstantiateAsync</c>。生成の途中でも取り消せる。Play モード外では <see cref="Instantiate"/> と同じ。</summary>
		InstantiateAsync,
	}

	/// <summary>読み込み 1 回ごとの指定。指定しなかった項目は <see cref="AssetchelTuning"/> の既定値を使う。</summary>
	public struct AssetLoadOptions
	{
		/// <summary>大きいほど先に処理する。既定 0。</summary>
		public int Priority;

		/// <summary>取得と、バンドルを開く処理に失敗したときの扱い。</summary>
		public AssetErrorHandling ErrorHandling;

		/// <summary>再試行の規則。null なら全体の既定。</summary>
		public AssetRetryOptions? Retry;

		public AssetUnloadObjects UnloadObjects;
		public AssetUnloadScope UnloadScope;
		public AssetDownloadOnLoad DownloadOnLoad;
		public CancellationToken Cancellation;

		/// <summary><c>InstantiateAsync</c> だけが使う。</summary>
		public AssetInstantiation Instantiation;
	}

	/// <summary><see cref="AssetLoader.DownloadAsync"/> の進み具合。</summary>
	public readonly struct AssetDownloadProgress
	{
		public AssetDownloadProgress(int files, int totalFiles, long bytes, long totalBytes)
		{
			Files = files;
			TotalFiles = totalFiles;
			Bytes = bytes;
			TotalBytes = totalBytes;
		}

		public int Files { get; }
		public int TotalFiles { get; }
		public long Bytes { get; }
		public long TotalBytes { get; }
	}

	/// <summary><see cref="AssetLoader.CheckUpdateAsync"/> の結果。</summary>
	public sealed class AssetchelUpdateInfo
	{
		public string Package { get; internal set; }
		public bool HasUpdate { get; internal set; }
		public string CurrentHash { get; internal set; }
		public string RemoteHash { get; internal set; }

		/// <summary>更新を適用した後に、取り直しが要るファイルの合計の大きさ。</summary>
		public long DownloadBytes { get; internal set; }
	}

	/// <summary>同梱の置き場が URL のとき、ファイルとして開けないもの（暗号化したバンドル、生データ）の扱い。</summary>
	public enum AssetBuiltinUrlFiles
	{
		/// <summary>使うたびにメモリに読む。暗号化したバンドルは、開いている間その大きさだけメモリを使う。</summary>
		ReadToMemory,

		/// <summary>初めて使うときに CacheRoot へ写し、以後はファイルとして使う。CacheRoot が無ければ <see cref="ReadToMemory"/> と同じ。</summary>
		CopyToCache,
	}

	/// <summary>パッケージの目録とバンドルの置き場。</summary>
	public sealed class AssetPackageSource
	{
		/// <summary>同梱した置き場（StreamingAssets など）。ここにあるものは最初から手元にある扱い。</summary>
		public string LocalRoot;

		/// <summary>取得元の URL。null なら <see cref="AssetchelSetup.RemoteBaseUrl"/> を使う。</summary>
		public string RemoteBaseUrl;

		/// <summary>暗号化したものを開く口。null なら <see cref="AssetchelSetup.Crypto"/> を使う。</summary>
		public IAssetchelCrypto Crypto;

		public static AssetPackageSource Local(string root) => new AssetPackageSource { LocalRoot = root };
		public static AssetPackageSource Remote(string baseUrl) => new AssetPackageSource { RemoteBaseUrl = baseUrl };
	}

	/// <summary><see cref="AssetLoader.TryCacheLoadAsync{T}(string, UnityEngine.Component)"/> の結果。</summary>
	public readonly struct AssetLoadResult<T>
	{
		public AssetLoadResult(bool isLoaded, T asset)
		{
			IsLoaded = isLoaded;
			Asset = asset;
		}

		/// <summary>手元にあって読めたら true。</summary>
		public bool IsLoaded { get; }

		/// <summary><see cref="IsLoaded"/> が false なら既定値。</summary>
		public T Asset { get; }
	}
}