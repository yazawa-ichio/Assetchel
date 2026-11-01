using System;
using System.Diagnostics;
using Assetchel.Logger;

namespace Assetchel
{
	/// <summary>
	/// ファイルは段を順に通り、2 つの段に同時には並ばないので、前後は 1 組で足りる。
	/// </summary>
	internal abstract class StageItem
	{
		internal StageItem StagePrev;
		internal StageItem StageNext;
		internal object StageList;
	}

	/// <summary>
	/// 優先度の高い順、同じ優先度なら古い順に始める。1 つの項目の例外で、ほかの項目やフレームの残りを止めない。
	/// </summary>
	internal sealed class Stage<T> where T : StageItem
	{
		sealed class Chain
		{
			public StageItem First;
			public StageItem Last;
			public int Count;
		}

		readonly Chain m_Pending = new Chain();
		readonly Chain m_Running = new Chain();
		readonly Func<T, int> m_Priority;
		readonly Action<T, Exception> m_OnError;

		/// <param name="onError">項目は列から外してから渡す。</param>
		public Stage(Func<T, int> priority, Action<T, Exception> onError)
		{
			m_Priority = priority;
			m_OnError = onError;
		}

		void Fail(T item, Exception exception)
		{
			try
			{
				m_OnError(item, exception);
			}
			catch (Exception handlerException)
			{
				Log.Error("{0}", handlerException);
			}
		}

		public int PendingCount => m_Pending.Count;
		public int RunningCount => m_Running.Count;

		/// <summary><c>StageNext</c> で辿る。</summary>
		public T FirstRunning => (T)m_Running.First;

		public static T Next(T item) => (T)item.StageNext;

		public bool IsPending(T item) => ReferenceEquals(item.StageList, m_Pending);

		public void Enqueue(T item)
		{
			if (item.StageList != null && !ReferenceEquals(item.StageList, m_Pending) && !ReferenceEquals(item.StageList, m_Running))
			{
				throw new InvalidOperationException("The item is already in another stage");
			}
			Unlink(item);
			var priority = m_Priority(item);
			// 同じ優先度が多いので、後ろから探すとたいてい末尾で止まる
			var after = m_Pending.Last;
			while (after != null && m_Priority((T)after) < priority)
			{
				after = after.StagePrev;
			}
			InsertAfter(m_Pending, after, item);
		}

		/// <summary>待っているものの優先度が上がったら呼ぶ。</summary>
		public void Reprioritize(T item)
		{
			if (IsPending(item))
			{
				Enqueue(item);
			}
		}

		public bool RemovePending(T item)
		{
			if (!IsPending(item))
			{
				return false;
			}
			Unlink(item);
			return true;
		}

		/// <summary><paramref name="onDone"/> の中で段が片付けられたら（止める処理など）、そこでやめる。</summary>
		public void Collect(Func<T, bool> isDone, Action<T> onDone)
		{
			var item = m_Running.First;
			while (item != null)
			{
				var next = item.StageNext;
				var finished = false;
				try
				{
					if (isDone((T)item))
					{
						finished = true;
						Unlink(item);
						onDone((T)item);
					}
				}
				catch (Exception exception)
				{
					finished = true;
					Unlink(item);
					Fail((T)item, exception);
				}
				if (finished && next != null && !ReferenceEquals(next.StageList, m_Running))
				{
					break;
				}
				item = next;
			}
		}

		/// <param name="start">始められなかったら false。その項目は捨てる。</param>
		/// <param name="budgetMs">始める処理に使ってよい時間。0 は無制限。</param>
		/// <param name="canStart">先頭が false ならそこでやめ、後ろも待たせる。</param>
		public void Start(int concurrency, Func<T, bool> start, float budgetMs = 0, Func<T, bool> canStart = null)
		{
			var begin = budgetMs > 0 ? Stopwatch.GetTimestamp() : 0;
			while (m_Running.Count < concurrency && m_Pending.First != null)
			{
				if (budgetMs > 0 && (Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency >= budgetMs)
				{
					break;
				}
				if (canStart != null && !canStart((T)m_Pending.First))
				{
					break;
				}
				var item = (T)m_Pending.First;
				Unlink(item);
				bool started;
				try
				{
					started = start(item);
				}
				catch (Exception exception)
				{
					started = false;
					Fail(item, exception);
				}
				if (started)
				{
					InsertAfter(m_Running, m_Running.Last, item);
				}
			}
		}

		public void DrainPending(System.Collections.Generic.List<T> into)
		{
			while (m_Pending.First != null)
			{
				var item = (T)m_Pending.First;
				Unlink(item);
				into.Add(item);
			}
		}

		public void Clear()
		{
			while (m_Pending.First != null)
			{
				Unlink(m_Pending.First);
			}
			while (m_Running.First != null)
			{
				Unlink(m_Running.First);
			}
		}

		static void InsertAfter(Chain chain, StageItem after, StageItem item)
		{
			item.StageList = chain;
			item.StagePrev = after;
			item.StageNext = after != null ? after.StageNext : chain.First;
			if (item.StageNext != null)
			{
				item.StageNext.StagePrev = item;
			}
			else
			{
				chain.Last = item;
			}
			if (after != null)
			{
				after.StageNext = item;
			}
			else
			{
				chain.First = item;
			}
			chain.Count++;
		}

		void Unlink(StageItem item)
		{
			var chain = ReferenceEquals(item.StageList, m_Pending) ? m_Pending : ReferenceEquals(item.StageList, m_Running) ? m_Running : null;
			if (chain == null)
			{
				return;
			}
			if (item.StagePrev != null)
			{
				item.StagePrev.StageNext = item.StageNext;
			}
			else
			{
				chain.First = item.StageNext;
			}
			if (item.StageNext != null)
			{
				item.StageNext.StagePrev = item.StagePrev;
			}
			else
			{
				chain.Last = item.StagePrev;
			}
			item.StagePrev = null;
			item.StageNext = null;
			item.StageList = null;
			chain.Count--;
		}
	}
}