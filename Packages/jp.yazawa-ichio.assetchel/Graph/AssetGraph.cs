using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Assetchel.Graph
{
	/// <summary>読んだアセットが、続けて読むものをローダーに登録する。</summary>
	public interface IAssetDependencies
	{
		void RegisterDependencies(AssetGraphLoader loader);
	}

	/// <summary>
	/// 読んだ中身から次のキーが決まる読み込み。根から辿って読み、結果を <see cref="AssetHolder"/> で返す。
	/// 寿命は全て最初に渡した持ち主に結ぶ。
	/// </summary>
	public static class AssetGraph
	{
		static readonly Dictionary<Type, List<Action<Object, AssetGraphLoader>>> s_Registered =
			new Dictionary<Type, List<Action<Object, AssetGraphLoader>>>();

		/// <summary>型の外から、続けて読むものの登録を足す。派生型にも効く。返したものを破棄すると外れる。</summary>
		public static IDisposable Register<T>(Action<T, AssetGraphLoader> register) where T : Object
		{
			if (register == null)
			{
				throw new ArgumentNullException(nameof(register));
			}
			if (!s_Registered.TryGetValue(typeof(T), out var list))
			{
				s_Registered[typeof(T)] = list = new List<Action<Object, AssetGraphLoader>>();
			}
			Action<Object, AssetGraphLoader> entry = (asset, loader) => register((T)asset, loader);
			list.Add(entry);
			return new Registration(() => list.Remove(entry));
		}

		public static ValueTask<AssetHolder> LoadAsync<T>(AssetRef<T> root, Component owner, AssetLoadOptions options = default) where T : Object
			=> Run(owner, options, loader => loader.Add(root));

		public static ValueTask<AssetHolder> LoadAsync<T>(AssetRef<T> root, GameObject owner, AssetLoadOptions options = default) where T : Object
			=> Run(owner, options, loader => loader.Add(root));

		public static ValueTask<AssetHolder> LoadAsync<T>(AssetRef<T> root, AssetScope owner, AssetLoadOptions options = default) where T : Object
			=> Run(owner, options, loader => loader.Add(root));

		public static ValueTask<AssetHolder> LoadAsync<T>(string root, Component owner, AssetLoadOptions options = default) where T : Object
			=> Run(owner, options, loader => loader.Add<T>(root));

		public static ValueTask<AssetHolder> LoadAsync<T>(string root, GameObject owner, AssetLoadOptions options = default) where T : Object
			=> Run(owner, options, loader => loader.Add<T>(root));

		public static ValueTask<AssetHolder> LoadAsync<T>(string root, AssetScope owner, AssetLoadOptions options = default) where T : Object
			=> Run(owner, options, loader => loader.Add<T>(root));

		/// <summary>
		/// 途中で失敗したら、読めた分も含めて全部手放す。そのため読む間は内部の <see cref="AssetScope"/> に結び、
		/// 全部読めてから持ち主へ移す。
		/// </summary>
		static async ValueTask<AssetHolder> Run(object owner, AssetLoadOptions options, Action<AssetGraphLoader> addRoot)
		{
			AssetLoader.RequireOwner(owner);
			var scope = new AssetScope(nameof(AssetGraph));
			try
			{
				var loader = new AssetGraphLoader(owner, scope, options);
				addRoot(loader);
				await loader.Drain();
				if (!AssetLoader.IsOwnerAlive(owner))
				{
					throw new OperationCanceledException("The owner was destroyed while loading the graph");
				}
				AssetLoader.TransferOwner(scope, owner);
				return loader.Holder;
			}
			finally
			{
				scope.Dispose();
			}
		}

		internal static void Expand(Object asset, AssetGraphLoader loader)
		{
			if (asset is IAssetDependencies dependencies)
			{
				dependencies.RegisterDependencies(loader);
			}
			for (var type = asset.GetType(); type != null && type != typeof(object); type = type.BaseType)
			{
				if (s_Registered.TryGetValue(type, out var list))
				{
					foreach (var register in list.ToArray())
					{
						register(asset, loader);
					}
				}
			}
		}

		sealed class Registration : IDisposable
		{
			Action m_Remove;

			public Registration(Action remove)
			{
				m_Remove = remove;
			}

			public void Dispose()
			{
				m_Remove?.Invoke();
				m_Remove = null;
			}
		}
	}

	/// <summary>1 回の <see cref="AssetGraph.LoadAsync{T}(AssetRef{T}, Component, AssetLoadOptions)"/> ごとに作られ、読むものを受け付ける。</summary>
	public sealed class AssetGraphLoader
	{
		readonly object m_Owner;
		readonly AssetScope m_Scope;
		readonly AssetLoadOptions m_Options;
		readonly HashSet<(string, Type)> m_Added = new HashSet<(string, Type)>();
		readonly TaskCompletionSource<bool> m_Drained = new TaskCompletionSource<bool>();
		int m_Remaining;
		ExceptionDispatchInfo m_Failure;
		bool m_Finished;

		internal AssetGraphLoader(object owner, AssetScope scope, AssetLoadOptions options)
		{
			m_Owner = owner;
			m_Scope = scope;
			m_Options = options;
		}

		internal AssetHolder Holder { get; } = new AssetHolder();

		/// <summary>読むものを登録する。その場で読み始める。登録済みのものは飛ばす。空の参照は無視する。</summary>
		public void Add<T>(AssetRef<T> reference) where T : Object
		{
			if (!reference.IsValid)
			{
				return;
			}
			Add<T>(reference.Key);
		}

		public void Add<T>(string key) where T : Object
		{
			if (key == null)
			{
				throw new ArgumentNullException(nameof(key));
			}
			RequireOpen();
			if (m_Added.Add((key, typeof(T))))
			{
				m_Remaining++;
				_ = Track(key, typeof(T), Load<T>(key));
			}
		}

		async Task Track(string key, Type type, ValueTask<Object> load)
		{
			try
			{
				var asset = await load;
				Holder.Set(key, type, asset);
				// 読む間は内部のスコープに結んでいるので、持ち主の破棄では止まらない。ここで見て、先を読まない
				if (m_Failure == null && !AssetLoader.IsOwnerAlive(m_Owner))
				{
					m_Failure = ExceptionDispatchInfo.Capture(new OperationCanceledException("The owner was destroyed while loading the graph"));
				}
				if (m_Failure == null)
				{
					AssetGraph.Expand(asset, this);
				}
			}
			catch (Exception error)
			{
				m_Failure ??= ExceptionDispatchInfo.Capture(error);
			}
			finally
			{
				m_Remaining--;
				if (m_Remaining == 0)
				{
					m_Finished = true;
					m_Drained.TrySetResult(true);
				}
			}
		}

		void RequireOpen()
		{
			if (m_Finished)
			{
				throw new InvalidOperationException("The load has finished. Register dependencies inside RegisterDependencies.");
			}
		}

		async ValueTask<Object> Load<T>(string key) where T : Object
		{
			return await AssetLoader.LoadAsync<T>(key, m_Scope, m_Options);
		}

		internal async ValueTask Drain()
		{
			if (m_Remaining > 0)
			{
				await m_Drained.Task;
			}
			m_Finished = true;
			m_Failure?.Throw();
		}
	}

	/// <summary><see cref="AssetGraph"/> の結果の入れ物。読み終わったものを同期に引く。寿命は持たない。</summary>
	public sealed class AssetHolder
	{
		readonly Dictionary<(string, Type), Object> m_Assets = new Dictionary<(string, Type), Object>();

		public int Count => m_Assets.Count;

		internal void Set(string key, Type type, Object asset)
		{
			m_Assets[(key, type)] = asset;
		}

		/// <summary>読んでいないものを引いたら例外。</summary>
		public T Resolve<T>(AssetRef<T> reference) where T : Object
		{
			return TryResolve(reference, out var asset)
				? asset
				: throw new KeyNotFoundException($"Not loaded: {reference}");
		}

		public T Resolve<T>(string key) where T : Object
		{
			return TryResolve<T>(key, out var asset)
				? asset
				: throw new KeyNotFoundException($"Not loaded: {key} ({typeof(T).Name})");
		}

		public bool TryResolve<T>(AssetRef<T> reference, out T asset) where T : Object
		{
			asset = null;
			return reference.IsValid && TryResolve(reference.Key, out asset);
		}

		public bool TryResolve<T>(string key, out T asset) where T : Object
		{
			if (m_Assets.TryGetValue((key, typeof(T)), out var exact) && exact is T typed)
			{
				asset = typed;
				return true;
			}
			foreach (var pair in m_Assets)
			{
				if (pair.Key.Item1 == key && pair.Value is T other)
				{
					asset = other;
					return true;
				}
			}
			asset = null;
			return false;
		}
	}
}