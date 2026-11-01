using System;

namespace Assetchel
{
	/// <summary>ライブラリの調整値と、エラーの扱いの既定値。実行中に差し替えられ、次のフレームから効く。</summary>
	[Serializable]
	public sealed class AssetchelTuning
	{
		/// <summary>同時に進める取得の数。</summary>
		public int DownloadConcurrency = 32;

		/// <summary>true なら、<see cref="LowPriorityBelow"/> より低い優先度の取得は、それ以上の優先度の取得が走っている間は始めない。</summary>
		public bool DeferLowPriorityDownloads;

		/// <summary>この値より低い優先度の取得を、低い優先度として扱う。</summary>
		public int LowPriorityBelow;

		/// <summary>低い優先度の取得だけが走るときの同時数。</summary>
		public int LowPriorityDownloadConcurrency = 1;

		/// <summary>同時に開くバンドルの数。</summary>
		public int OpenConcurrency = 8;

		/// <summary>Unity に渡しておく読み込みの数。</summary>
		public int ReadConcurrency = 32;

		/// <summary>1 フレームに継続を走らせてよい時間（ms）。0 は無制限。</summary>
		public float DeliveryBudgetMs;

		/// <summary>取得したバンドルは開くときに CRC で、生データは使うときに MD5 で照合し、合わなければ取り直す。同梱したものは照合しない。</summary>
		public bool VerifyCrc;

		/// <summary>照合に通ってから、もう一度照合するまでの時間（秒）。0 は開くたびに照合する。負の値はその起動の間照合しない。</summary>
		public float VerificationLifetimeSeconds;

		/// <summary>手元に無いバンドルを、読み込みの途中で取りに行くか。</summary>
		public bool DownloadOnLoad = true;

		/// <summary>数が 0 になってから閉じ始めるまでの時間（秒）。負の値は無期限（<see cref="AssetLoader.UnloadUnused"/> を呼ぶまで閉じない）。</summary>
		public float UnloadDelaySeconds = 10f;

		/// <summary>同時に進める <c>UnloadAsync</c> の数。</summary>
		public int UnloadConcurrency = 32;

		/// <summary>1 フレームに閉じる処理を始めるのに使ってよい時間（ms）。0 は無制限。</summary>
		public float UnloadBudgetMs = 4f;

		/// <summary>閉じるときに読み込んだものも破棄するか。</summary>
		public AssetUnloadObjects UnloadObjects = AssetUnloadObjects.Destroy;

		/// <summary><see cref="UnloadObjects"/> の指定を依存バンドルにも当てるか。</summary>
		public AssetUnloadScope UnloadScope = AssetUnloadScope.IncludeDependencies;

		public AssetRetryOptions Retry = AssetRetryOptions.Default;

		/// <summary>目録の取得に失敗したとき。既定は再試行して、尽きたら問い合わせ。</summary>
		public AssetErrorHandling CatalogErrors = AssetErrorHandling.Ask;

		/// <summary>ダウンロードに失敗したとき。既定は再試行して、尽きたら問い合わせ。</summary>
		public AssetErrorHandling DownloadErrors = AssetErrorHandling.Ask;

		/// <summary>バンドルを開けなかったとき。既定は取り直し（1 回）して、だめなら失敗。</summary>
		public AssetErrorHandling OpenErrors = AssetErrorHandling.Redownload;

		/// <summary>同梱の置き場が URL（Android の APK の中）のときの扱い。初期化とパッケージの連結のときに決まる。</summary>
		public AssetBuiltinUrlFiles BuiltinUrlFiles = AssetBuiltinUrlFiles.ReadToMemory;

		public static AssetchelTuning Default => new AssetchelTuning();

		public AssetchelTuning Clone()
		{
			return (AssetchelTuning)MemberwiseClone();
		}
	}
}