using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Assetchel.Logger;
using UnityEngine;

namespace Assetchel
{
	public enum AssetchelErrorKind
	{
		/// <summary>目録の取得。版・目録が取れない、形式が壊れている。</summary>
		Catalog,

		/// <summary>ダウンロード。通信エラー、タイムアウト、HTTP エラー、大きさの不一致。</summary>
		Download,

		/// <summary>保存。空き容量不足、書き込みの失敗。</summary>
		Storage,

		/// <summary>バンドルを開く。ファイルが壊れている、復号できない。</summary>
		OpenBundle,

		/// <summary>読み込み時の取得を許さない設定で、手元に無い。</summary>
		NotDownloaded,

		/// <summary>アセットを読む。キーが目録に無い、型が合わない。</summary>
		LoadAsset,
	}

	public enum AssetErrorHandling
	{
		/// <summary>全体の既定に従う。</summary>
		Default,

		/// <summary>再試行し、尽きたら失敗。</summary>
		Retry,

		/// <summary>手元のファイルを消して取り直す（1 回）。壊れたファイル向け。</summary>
		Redownload,

		/// <summary>その場で失敗。</summary>
		Fail,

		/// <summary>再試行し、尽きたら <see cref="AssetLoader.ErrorHandler"/> に判断を委ねる。登録が無ければ失敗。</summary>
		Ask,
	}

	[Serializable]
	public struct AssetRetryOptions
	{
		/// <summary>1 組の中で、何も聞かずに再試行する回数。0 なら暗黙には再試行しない。</summary>
		public int MaxCount;

		/// <summary>
		/// 組の数。1 組を使い切るたびに <see cref="AssetLoader.RetryHandler"/> に問い合わせ、許されたら次の組を始める。
		/// 0 と 1、またはフックが無ければ 1 組だけ。
		/// </summary>
		public int ExplicitCount;

		/// <summary>初回の待ち（秒）。</summary>
		public float InitialDelaySeconds;

		/// <summary>回ごとに待ちを何倍にするか。</summary>
		public float DelayMultiplier;

		/// <summary>待ちの上限（秒）。</summary>
		public float MaxDelaySeconds;

		/// <summary>待ちに加えるゆらぎの幅（0.2 なら ±20%）。</summary>
		public float Jitter;

		/// <summary>応答が途絶えてから打ち切るまで（秒）。0 は打ち切らない。</summary>
		public float TimeoutSeconds;

		public static AssetRetryOptions Default => new AssetRetryOptions
		{
			MaxCount = 3,
			ExplicitCount = 3,
			InitialDelaySeconds = 1,
			DelayMultiplier = 2,
			MaxDelaySeconds = 30,
			Jitter = 0.2f,
			TimeoutSeconds = 30,
		};

		/// <summary><paramref name="attempt"/> 回目（1 から）の失敗の後に待つ時間。</summary>
		public double DelayAfter(int attempt, System.Random random)
		{
			var delay = InitialDelaySeconds * Math.Pow(Math.Max(DelayMultiplier, 1), Math.Max(attempt - 1, 0));
			delay = Math.Min(delay, Math.Max(MaxDelaySeconds, InitialDelaySeconds));
			if (Jitter > 0)
			{
				delay *= 1 + (random.NextDouble() * 2 - 1) * Jitter;
			}
			return Math.Max(delay, 0);
		}
	}

	/// <summary><see cref="AssetLoader.Error"/> に流すエラー。</summary>
	public sealed class AssetchelError
	{
		public AssetchelErrorKind Kind { get; internal set; }

		/// <summary>端末が未接続で失敗した。再試行の回数には数えない。</summary>
		public bool Offline { get; internal set; }

		/// <summary>キー、バンドル名、パッケージ名など、何についてのエラーか。</summary>
		public string Subject { get; internal set; }

		public string Url { get; internal set; }

		/// <summary>何回目の試行で起きたか（1 から）。</summary>
		public int Attempt { get; internal set; }

		/// <summary>HTTP の応答コード。通信以外は 0。</summary>
		public long ResponseCode { get; internal set; }

		public Exception Exception { get; internal set; }

		/// <summary>この後に再試行するか。false なら、この後は問い合わせか失敗になる。</summary>
		public bool WillRetry { get; internal set; }

		/// <summary>取得した置き場がある領域の空き容量（バイト）。ダウンロードと保存のエラーで、取れたときだけ入る。</summary>
		public long? FreeStorageBytes { get; internal set; }

		/// <summary>ダウンロードの UnityWebRequest の結果。通信以外は null。</summary>
		public UnityEngine.Networking.UnityWebRequest.Result? RequestResult { get; internal set; }

		public override string ToString()
		{
			return $"[{Kind}] {Subject} (attempt {Attempt}{(WillRetry ? ", will retry" : "")}): {Exception?.Message}";
		}
	}

	/// <summary>
	/// 明示の再試行の問い合わせ。<see cref="Retry"/> か <see cref="Abort"/> を呼ぶまで、加わった取得は止まったまま待つ。
	/// 返事はどのスレッドから呼んでもよい。
	/// </summary>
	public sealed class AssetchelRetryRequest
	{
		readonly object m_Gate;
		readonly Action<AssetchelRetryRequest, bool> m_OnAnswer;
		readonly List<AssetchelError> m_Errors = new List<AssetchelError>();
		TaskCompletionSource<bool> m_Answered;
		bool m_IsAnswered;
		bool m_Retry;

		internal readonly List<FileState> Files = new List<FileState>();

		internal AssetchelRetryRequest(object gate, Action<AssetchelRetryRequest, bool> onAnswer)
		{
			m_Gate = gate;
			m_OnAnswer = onAnswer;
		}

		/// <summary>加わった取得のエラー。メインスレッドで後ろに増えるので、メインスレッドで読む。</summary>
		public IReadOnlyList<AssetchelError> Errors => m_Errors;

		/// <summary>2 件目からのエラーが加わったときに、メインスレッドで呼ぶ。</summary>
		public event Action<AssetchelError> ErrorAdded;

		public bool IsAnswered
		{
			get
			{
				lock (m_Gate)
				{
					return m_IsAnswered;
				}
			}
		}

		/// <summary>加わった取得全部を、次の組から取り直す。</summary>
		public void Retry() => Answer(true);

		/// <summary>加わった取得全部を、失敗にする。</summary>
		public void Abort() => Answer(false);

		void Answer(bool retry)
		{
			TaskCompletionSource<bool> answered;
			lock (m_Gate)
			{
				if (m_IsAnswered)
				{
					return;
				}
				m_IsAnswered = true;
				m_Retry = retry;
				answered = m_Answered;
				// 返事の後に加わって取り残される取得を作らないよう、加えるのと同じ鍵の中で渡す
				m_OnAnswer(this, retry);
			}
			answered?.TrySetResult(retry);
		}

		/// <summary>メインスレッドで呼ぶ。</summary>
		internal bool TryAdd(FileState file, AssetchelError error)
		{
			lock (m_Gate)
			{
				if (m_IsAnswered)
				{
					return false;
				}
				if (file != null)
				{
					Files.Add(file);
				}
				m_Errors.Add(error);
				return true;
			}
		}

		/// <summary>返事の前なら外す。メインスレッドで呼ぶ。</summary>
		internal bool TryRemove(FileState file)
		{
			lock (m_Gate)
			{
				return !m_IsAnswered && Files.Remove(file);
			}
		}

		internal void RaiseAdded(AssetchelError error)
		{
			try
			{
				ErrorAdded?.Invoke(error);
			}
			catch (Exception exception)
			{
				Log.Error("{0}", exception);
			}
		}

		/// <summary>返事を呼んだ時点で終わる（核のフレームの処理を待たない）。取り消されたら返事を待たずに投げる。</summary>
		internal async Task<bool> WaitAnswer(CancellationToken cancellation)
		{
			Task<bool> answer;
			lock (m_Gate)
			{
				if (m_IsAnswered)
				{
					return m_Retry;
				}
				m_Answered ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				answer = m_Answered.Task;
			}
			if (!cancellation.CanBeCanceled)
			{
				return await answer;
			}
			var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			using (cancellation.Register(() => cancelled.TrySetCanceled(cancellation)))
			{
				return await await Task.WhenAny(answer, cancelled.Task);
			}
		}
	}

	/// <summary>故障の注入。開発ビルドと Editor でだけ効く。</summary>
	[Serializable]
	public sealed class AssetchelDevelopmentFaults
	{
		/// <summary>この割合（0〜1）でダウンロードを失敗させる。</summary>
		public float DownloadFailureRate;

		/// <summary>失敗させるときの HTTP の応答コード。0 なら通信エラーとして扱う。</summary>
		public int ForcedStatus;

		/// <summary>URL にこの文字列を含むものにだけ効かせる。空なら全部。</summary>
		public string UrlContains;

		/// <summary>応答をこの時間（秒）遅らせる。</summary>
		public float DelaySeconds;

		/// <summary>受け取ったファイルをこのバイト数で切る（壊れた応答）。0 なら切らない。</summary>
		public long TruncateBytes;

		/// <summary>端末が未接続のふりをする。失敗を再試行の回数に数えず、外すまで再試行を待つ。</summary>
		public bool Offline;

		internal bool Applies(string url)
		{
			return string.IsNullOrEmpty(UrlContains) || url.IndexOf(UrlContains, StringComparison.Ordinal) >= 0;
		}
	}

	/// <summary>1 つのファイルに当てる取得の規則。最初にそのファイルを求めた読み込みの指定を使う。</summary>
	internal struct DownloadPolicy
	{
		public AssetErrorHandling Handling;
		public AssetErrorHandling OpenHandling;
		public AssetRetryOptions Retry;
	}
}