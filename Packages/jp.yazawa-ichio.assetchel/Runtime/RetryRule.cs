using System;

namespace Assetchel
{
	/// <summary>目録とファイルで共有する。</summary>
	internal static class RetryRule
	{
		internal struct Outcome
		{
			/// <summary>回数に数えず、つながるまで待って再試行する。</summary>
			public bool Offline;

			/// <summary>何も聞かずに再試行する。</summary>
			public bool Implicit;

			/// <summary>リトライの口に聞き、許されたら次の組を始める。</summary>
			public bool Explicit;

			/// <summary>問い合わせの口に聞く。</summary>
			public bool Ask;

			/// <summary>組をまたいだ通しの番号（1 から）。</summary>
			public int Attempt;

			/// <summary>秒。</summary>
			public double Delay;

			public bool WillRetry => Implicit || Explicit;
		}

		public static bool IsRetryableStatus(long code) => !(code >= 400 && code < 500 && code != 408 && code != 429);

		/// <param name="retryable">保存の失敗などは false。応答コードはここでも見る。</param>
		/// <param name="attempts">今の組の中での失敗の数。未接続でなければ 1 増やす。</param>
		/// <param name="wanted">待つ者が居るか。</param>
		public static Outcome Decide(bool retryable, long code, string retryAfter, bool isOffline, AssetErrorHandling handling, AssetRetryOptions retry,
			ref int attempts, int rounds, bool hasRetryHook, bool hasErrorHandler, bool wanted, Random random)
		{
			retryable &= IsRetryableStatus(code);
			var outcome = new Outcome { Offline = retryable && isOffline };
			if (!outcome.Offline)
			{
				attempts++;
			}
			var allowed = retryable && handling != AssetErrorHandling.Fail && wanted;
			outcome.Implicit = allowed && (outcome.Offline || attempts <= retry.MaxCount);
			outcome.Explicit = allowed && !outcome.Implicit && hasRetryHook && rounds + 1 < Math.Max(1, retry.ExplicitCount);
			outcome.Ask = !outcome.WillRetry && retryable && wanted && handling == AssetErrorHandling.Ask && hasErrorHandler;
			outcome.Attempt = rounds * (retry.MaxCount + 1) + Math.Max(1, attempts);
			outcome.Delay = retry.DelayAfter(Math.Max(1, attempts), random);
			if ((code == 429 || code == 503) && double.TryParse(retryAfter, out var seconds) && seconds > 0)
			{
				outcome.Delay = seconds;
			}
			return outcome;
		}
	}
}