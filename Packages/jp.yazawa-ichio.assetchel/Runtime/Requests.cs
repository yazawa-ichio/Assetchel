using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Assetchel
{
	/// <summary>
	/// 同じキーと型の要求は 1 つの <see cref="AssetJob"/> に合流する。
	/// 返した <c>ValueTask</c> が待たれた後（または結果を渡した後）にプールへ戻して使い回す。
	/// </summary>
	internal abstract class Request
	{
		public Lease Lease;
		public AssetJob Job;
		public int Priority;
		public CancellationTokenRegistration Cancellation;

		/// <summary>終わったらプールへ戻す。</summary>
		public AssetchelRuntime.CancelTicket Ticket;

		/// <summary>取り消しの通知が、使い回した後の別の読み込みに当たらないようにする。</summary>
		public int Generation;

		/// <summary>false なら失敗にする。</summary>
		public abstract bool Accepts(UnityEngine.Object asset);

		public abstract void Deliver(UnityEngine.Object asset);
		public abstract void Fail(Exception exception);

		protected void ClearState()
		{
			Lease = null;
			Job = null;
			Priority = 0;
			Cancellation.Dispose();
			Cancellation = default;
			Ticket = null;
			Generation++;
		}

		/// <summary>
		/// 完了させるのは常にメインスレッドなので、同期コンテキストに積まない。積むと続きが次のフレームになる。
		/// </summary>
		protected static ValueTaskSourceOnCompletedFlags WithoutContext(ValueTaskSourceOnCompletedFlags flags)
		{
			return flags & ~ValueTaskSourceOnCompletedFlags.UseSchedulingContext;
		}

		/// <summary>
		/// 版違い（受け取り済み）と未完了は、プールへ戻してはいけないので、ここで例外にする。
		/// </summary>
		internal static void EnsureConsumable<TResult>(ref ManualResetValueTaskSourceCore<TResult> core, short token)
		{
			if (core.GetStatus(token) == ValueTaskSourceStatus.Pending)
			{
				throw new InvalidOperationException("The operation has not completed yet");
			}
		}
	}

	internal sealed class AssetRequest<T> : Request, IValueTaskSource<T> where T : UnityEngine.Object
	{
		static readonly Stack<AssetRequest<T>> s_Pool = new Stack<AssetRequest<T>>();

		ManualResetValueTaskSourceCore<T> m_Core;

		public static AssetRequest<T> Rent()
		{
			return s_Pool.Count > 0 ? s_Pool.Pop() : new AssetRequest<T>();
		}

		public ValueTask<T> Task => new ValueTask<T>(this, m_Core.Version);

		public override bool Accepts(UnityEngine.Object asset) => asset is T;
		public override void Deliver(UnityEngine.Object asset) => m_Core.SetResult((T)asset);
		public override void Fail(Exception exception) => m_Core.SetException(exception);

		public T GetResult(short token)
		{
			EnsureConsumable(ref m_Core, token);
			try
			{
				return m_Core.GetResult(token);
			}
			finally
			{
				m_Core.Reset();
				ClearState();
				s_Pool.Push(this);
			}
		}

		public ValueTaskSourceStatus GetStatus(short token) => m_Core.GetStatus(token);

		public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
		{
			m_Core.OnCompleted(continuation, state, token, WithoutContext(flags));
		}
	}

	/// <summary><c>TryCacheLoadAsync</c> の要求。</summary>
	internal sealed class TryRequest<T> : Request, IValueTaskSource<AssetLoadResult<T>> where T : UnityEngine.Object
	{
		static readonly Stack<TryRequest<T>> s_Pool = new Stack<TryRequest<T>>();

		ManualResetValueTaskSourceCore<AssetLoadResult<T>> m_Core;

		public static TryRequest<T> Rent()
		{
			return s_Pool.Count > 0 ? s_Pool.Pop() : new TryRequest<T>();
		}

		public ValueTask<AssetLoadResult<T>> Task => new ValueTask<AssetLoadResult<T>>(this, m_Core.Version);

		public override bool Accepts(UnityEngine.Object asset) => asset is T;
		public override void Deliver(UnityEngine.Object asset) => m_Core.SetResult(new AssetLoadResult<T>(true, (T)asset));
		public override void Fail(Exception exception) => m_Core.SetException(exception);

		public AssetLoadResult<T> GetResult(short token)
		{
			EnsureConsumable(ref m_Core, token);
			try
			{
				return m_Core.GetResult(token);
			}
			finally
			{
				m_Core.Reset();
				ClearState();
				s_Pool.Push(this);
			}
		}

		public ValueTaskSourceStatus GetStatus(short token) => m_Core.GetStatus(token);

		public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
		{
			m_Core.OnCompleted(continuation, state, token, WithoutContext(flags));
		}
	}

	/// <summary>
	/// <c>PreloadAsync</c> の全体。1 つでも失敗したら、読めた分の保持も手放してから失敗を返す。
	/// </summary>
	internal sealed class PreloadRequest : IValueTaskSource
	{
		static readonly Stack<PreloadRequest> s_Pool = new Stack<PreloadRequest>();

		ManualResetValueTaskSourceCore<bool> m_Core;
		int m_Remaining;
		Exception m_Error;

		public AssetchelRuntime Runtime;

		/// <summary>失敗したら、結んだときと世代が同じものだけを手放す。</summary>
		public readonly List<(Lease Lease, int Generation)> Leases = new List<(Lease, int)>();

		public static PreloadRequest Rent()
		{
			return s_Pool.Count > 0 ? s_Pool.Pop() : new PreloadRequest();
		}

		public ValueTask Task => new ValueTask(this, m_Core.Version);

		public void Expect(int count)
		{
			m_Remaining = count;
		}

		public void OnPartFinished(Exception error)
		{
			if (error != null && m_Error == null)
			{
				m_Error = error;
			}
			m_Remaining--;
			if (m_Remaining > 0)
			{
				return;
			}
			if (m_Error != null)
			{
				foreach (var (lease, generation) in Leases)
				{
					if (lease.Generation == generation)
					{
						Runtime.ReleaseLease(lease);
					}
				}
				m_Core.SetException(m_Error);
				return;
			}
			m_Core.SetResult(true);
		}

		public void GetResult(short token)
		{
			Request.EnsureConsumable(ref m_Core, token);
			try
			{
				m_Core.GetResult(token);
			}
			finally
			{
				Recycle();
			}
		}

		/// <summary>待たれずに終わったとき（全部読み込み済みだった）にも呼ぶ。</summary>
		public void Recycle()
		{
			m_Core.Reset();
			m_Error = null;
			m_Remaining = 0;
			Runtime = null;
			Leases.Clear();
			s_Pool.Push(this);
		}

		public ValueTaskSourceStatus GetStatus(short token) => m_Core.GetStatus(token);

		public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
		{
			m_Core.OnCompleted(continuation, state, token, flags & ~ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
		}
	}

	internal sealed class PreloadPart : Request
	{
		static readonly Stack<PreloadPart> s_Pool = new Stack<PreloadPart>();

		public PreloadRequest Parent;

		public static PreloadPart Rent(PreloadRequest parent)
		{
			var part = s_Pool.Count > 0 ? s_Pool.Pop() : new PreloadPart();
			part.Parent = parent;
			return part;
		}

		public override bool Accepts(UnityEngine.Object asset) => asset != null;
		public override void Deliver(UnityEngine.Object asset) => Finish(null);
		public override void Fail(Exception exception) => Finish(exception);

		void Finish(Exception error)
		{
			var parent = Parent;
			Parent = null;
			ClearState();
			s_Pool.Push(this);
			parent.OnPartFinished(error);
		}
	}

	/// <summary>シーン（バンドルを開くまで）と、ファイルが手元に来るのを待つのに使う。</summary>
	internal sealed class SignalRequest : Request, IValueTaskSource
	{
		static readonly Stack<SignalRequest> s_Pool = new Stack<SignalRequest>();

		ManualResetValueTaskSourceCore<bool> m_Core;

		SignalRequest()
		{
			Callback = error =>
			{
				if (error == null)
				{
					Deliver(null);
				}
				else
				{
					Fail(error);
				}
			};
		}

		/// <summary>ファイルの待ちに登録する口。インスタンスごとに 1 つ作って使い回す。</summary>
		public Action<Exception> Callback { get; }

		public static SignalRequest Rent()
		{
			return s_Pool.Count > 0 ? s_Pool.Pop() : new SignalRequest();
		}

		public ValueTask Task => new ValueTask(this, m_Core.Version);

		public override bool Accepts(UnityEngine.Object asset) => true;
		public override void Deliver(UnityEngine.Object asset) => m_Core.SetResult(true);
		public override void Fail(Exception exception) => m_Core.SetException(exception);

		public void GetResult(short token)
		{
			EnsureConsumable(ref m_Core, token);
			try
			{
				m_Core.GetResult(token);
			}
			finally
			{
				m_Core.Reset();
				ClearState();
				s_Pool.Push(this);
			}
		}

		public ValueTaskSourceStatus GetStatus(short token) => m_Core.GetStatus(token);

		public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
		{
			m_Core.OnCompleted(continuation, state, token, WithoutContext(flags));
		}
	}
}