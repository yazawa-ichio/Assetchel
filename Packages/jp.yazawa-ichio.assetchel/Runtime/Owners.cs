using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

namespace Assetchel
{
	/// <summary>
	/// 使い回すので、外で持つ側は <see cref="Generation"/> を覚えておき、違っていたら触らない。
	/// </summary>
	internal sealed class Lease
	{
		/// <summary><see cref="BundleInfo.States"/> を共有するので書き換えない。</summary>
		public BundleState[] Bundles;

		public object Owner;
		public string Key;

		/// <summary>読み込みが終わる前なら、その要求。</summary>
		public Request Pending;

		/// <summary>復号した平文のパスを渡した保持なら、そのパス。手放したら使い手を 1 つ減らす。</summary>
		public string PlainPath;

		/// <summary>取得した置き場の生データのパスを渡した保持なら、そのファイル名。持たれている間は掃除で消さない。</summary>
		public string HeldFile;

		public bool Released;
		public int Generation;

		internal OwnerRegistry.Record Record;
		internal Lease OwnerPrev;
		internal Lease OwnerNext;
	}

	/// <summary>
	/// 持ち主を区切りに、まとめて手放せるようにした入れ物。GameObject を持たない場所で使う。
	/// </summary>
	public sealed class AssetScope : IDisposable
	{
		string m_Name;
		readonly string m_Purpose;
		readonly string m_Key;

		public AssetScope(string name = null)
		{
			m_Name = name ?? nameof(AssetScope);
		}

		/// <summary>名前は調べるときにしか使わないので、要るまで連結しない。</summary>
		internal AssetScope(string purpose, string key)
		{
			m_Purpose = purpose;
			m_Key = key;
		}

		public string Name => m_Name ??= m_Purpose + " " + m_Key;
		public bool IsDisposed { get; private set; }

		/// <summary>この持ち主で読んだものを全部手放す。</summary>
		public void Dispose()
		{
			if (IsDisposed)
			{
				return;
			}
			IsDisposed = true;
			AssetLoader.ReleaseOwner(this);
		}

		public override string ToString()
		{
			return Name;
		}
	}

	/// <summary>保持は連結リストで持ち、記録は使い回すので、読み込みと解放で配列を作り直さない。</summary>
	internal sealed class OwnerRegistry
	{
		sealed class ReferenceComparer : IEqualityComparer<object>
		{
			public static readonly ReferenceComparer Instance = new ReferenceComparer();
			public new bool Equals(object x, object y) => ReferenceEquals(x, y);
			public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
		}

		internal sealed class Record
		{
			public object Owner;
			public UnityEngine.Object UnityOwner;
			public Lease First;
			public int Count;
			public Record UnityPrev;
			public Record UnityNext;
		}

		// UnityEngine.Object は破棄後に別の破棄済みと等しくなるので、参照で比べる
		readonly Dictionary<object, Record> m_Records = new Dictionary<object, Record>(ReferenceComparer.Instance);
		readonly Stack<Record> m_RecordPool = new Stack<Record>();
		readonly Action<Lease> m_OnReleased;
		Record m_UnityFirst;

		public OwnerRegistry(Action<Lease> onReleased)
		{
			m_OnReleased = onReleased;
		}

		public int LeaseCount { get; private set; }

		public void Add(object owner, Lease lease)
		{
			if (!m_Records.TryGetValue(owner, out var record))
			{
				record = m_RecordPool.Count > 0 ? m_RecordPool.Pop() : new Record();
				record.Owner = owner;
				if (owner is UnityEngine.Object unityOwner)
				{
					record.UnityOwner = unityOwner;
					record.UnityNext = m_UnityFirst;
					if (m_UnityFirst != null)
					{
						m_UnityFirst.UnityPrev = record;
					}
					m_UnityFirst = record;
				}
				m_Records.Add(owner, record);
			}
			lease.Record = record;
			lease.OwnerPrev = null;
			lease.OwnerNext = record.First;
			if (record.First != null)
			{
				record.First.OwnerPrev = lease;
			}
			record.First = lease;
			record.Count++;
			LeaseCount++;
		}

		/// <summary>読み込みの失敗や取り消しで使う。</summary>
		public void Remove(Lease lease)
		{
			var record = lease.Record;
			if (record == null)
			{
				return;
			}
			Detach(record, lease);
			if (record.Count == 0)
			{
				m_Records.Remove(record.Owner);
				Recycle(record);
			}
		}

		void Detach(Record record, Lease lease)
		{
			if (lease.OwnerPrev != null)
			{
				lease.OwnerPrev.OwnerNext = lease.OwnerNext;
			}
			else
			{
				record.First = lease.OwnerNext;
			}
			if (lease.OwnerNext != null)
			{
				lease.OwnerNext.OwnerPrev = lease.OwnerPrev;
			}
			lease.OwnerPrev = null;
			lease.OwnerNext = null;
			lease.Record = null;
			record.Count--;
			LeaseCount--;
		}

		void Recycle(Record record)
		{
			if (record.UnityOwner is not null)
			{
				if (record.UnityPrev != null)
				{
					record.UnityPrev.UnityNext = record.UnityNext;
				}
				else
				{
					m_UnityFirst = record.UnityNext;
				}
				if (record.UnityNext != null)
				{
					record.UnityNext.UnityPrev = record.UnityPrev;
				}
			}
			record.Owner = null;
			record.UnityOwner = null;
			record.First = null;
			record.Count = 0;
			record.UnityPrev = null;
			record.UnityNext = null;
			m_RecordPool.Push(record);
		}

		public void ReleaseOwner(object owner)
		{
			if (!m_Records.Remove(owner, out var record))
			{
				return;
			}
			while (record.First != null)
			{
				var lease = record.First;
				Detach(record, lease);
				m_OnReleased(lease);
			}
			Recycle(record);
		}

		/// <summary><c>InstantiateAsync</c> で、生成したインスタンスへ渡すときに使う。</summary>
		public void Transfer(object from, object to)
		{
			if (!m_Records.Remove(from, out var record))
			{
				return;
			}
			while (record.First != null)
			{
				var lease = record.First;
				Detach(record, lease);
				lease.Owner = to;
				Add(to, lease);
			}
			Recycle(record);
		}

		/// <summary>破棄された GameObject と Component の持ち主を手放す。毎フレーム呼ぶ。</summary>
		public void Sweep()
		{
			var record = m_UnityFirst;
			while (record != null)
			{
				var next = record.UnityNext;
				if (record.UnityOwner == null)
				{
					ReleaseOwner(record.Owner);
				}
				record = next;
			}
		}

		public void CollectOwners(List<object> into)
		{
			into.AddRange(m_Records.Keys);
		}

		public void Describe(StringBuilder text)
		{
			foreach (var record in m_Records.Values)
			{
				var name = record.UnityOwner is not null && record.UnityOwner == null ? "(destroyed)" : record.Owner.ToString();
				for (var lease = record.First; lease != null; lease = lease.OwnerNext)
				{
					text.Append("  ").Append(lease.Key).Append(" <- ").Append(name).Append('\n');
				}
			}
		}

		public void Clear()
		{
			foreach (var record in m_Records.Values)
			{
				while (record.First != null)
				{
					Detach(record, record.First);
				}
			}
			m_Records.Clear();
			m_UnityFirst = null;
			LeaseCount = 0;
		}
	}
}