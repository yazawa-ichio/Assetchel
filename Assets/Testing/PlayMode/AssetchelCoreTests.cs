using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Assetchel.Testing;
using Assetchel;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Assetchel.Tests
{
	/// <summary>
	/// Assetchel の核を、試験用の設定で焼いた出力で通す。
	/// </summary>
	/// <remarks>
	/// 素材と出力は、テストの前に <see cref="AssetchelFixtureSetup"/> が作る。
	/// </remarks>
	[PrebuildSetup(typeof(AssetchelFixtureSetup))]
	public sealed class AssetchelCoreTests
	{
		[Serializable]
		internal sealed class CatalogView
		{
			public BundleView[] Bundles = Array.Empty<BundleView>();
			public EntryView[] Entries = Array.Empty<EntryView>();
			public DependencyView[] DependsOn = Array.Empty<DependencyView>();
			public DependencySetView[] DependencySets = Array.Empty<DependencySetView>();
		}

		[Serializable]
		internal sealed class DependencySetView
		{
			public int[] Bundles = Array.Empty<int>();
		}

		[Serializable]
		internal sealed class BundleView
		{
			public string Name;
			public int DependencySet = -1;
			public bool Scene;
			public bool Encrypted;
		}

		[Serializable]
		internal sealed class EntryView
		{
			public string Key;
			public int Bundle;
			public string Type;
			public string[] Variants = Array.Empty<string>();
		}

		[Serializable]
		internal sealed class DependencyView
		{
			public string Package;
			public BundleRefView[] Bundles = Array.Empty<BundleRefView>();
		}

		[Serializable]
		internal sealed class BundleRefView
		{
			public string Name;
			public string Hash;
		}

		internal static string Root()
		{
			var root = TestPaths.Project(Path.Combine("AssetchelBuild", "StandaloneWindows64", "development"));
			if (!File.Exists(Path.Combine(root, "base.version")))
			{
				Assert.Fail("焼いた出力がありません: " + root);
			}
			return root;
		}

		internal static CatalogView ReadCatalog(string root, string package)
		{
			var hash = File.ReadAllText(Path.Combine(root, package + ".version")).Trim();
			return JsonUtility.FromJson<CatalogView>(File.ReadAllText(Path.Combine(root, package + "_" + hash + ".json")));
		}

		static string FirstKey(CatalogView catalog, string type)
		{
			return catalog.Entries.First(entry => entry.Type == type && entry.Variants.Length == 0).Key;
		}

		internal static void Initialize(string root, float unloadDelay = 0.2f)
		{
			AssetLoader.Initialize(new AssetchelSetup
			{
				BuiltinRoot = root,
				Crypto = new TestCrypto(),
				Tuning = new AssetchelTuning { UnloadDelaySeconds = unloadDelay },
			});
		}

		[SetUp]
		public void SetUp()
		{
			// 焼いたものから読む（ユーザーごとの設定に左右されないよう明示する）
			AssetchelTestHook.Use(false);
		}

		[TearDown]
		public void TearDown()
		{
			AssetLoader.Shutdown();
			AssetchelTestHook.Restore();
			AssetLoader.AppVersionOverride = null;
		}

		internal static IEnumerator Wait<T>(ValueTask<T> task, Action<T> onResult)
		{
			var awaited = task.AsTask();
			// フレーム数で区切ると、フレームが速く回る実行では取得が間に合わない。時間で区切る
			var limit = Time.realtimeSinceStartup + 30;
			while (!awaited.IsCompleted && Time.realtimeSinceStartup < limit)
			{
				yield return null;
			}
			Assert.That(awaited.IsCompleted, Is.True, "終わりません");
			if (awaited.IsFaulted)
			{
				throw awaited.Exception.InnerException;
			}
			onResult(awaited.Result);
		}

		internal static IEnumerator WaitUntil(Func<bool> condition, float seconds, string message)
		{
			var limit = Time.realtimeSinceStartup + seconds;
			while (!condition() && Time.realtimeSinceStartup < limit)
			{
				yield return null;
			}
			Assert.That(condition(), Is.True, message);
		}

		[Test]
		public void CatalogHasAutoBundlesShaderBundleAndPackages()
		{
			var root = Root();
			var catalog = ReadCatalog(root, "base");
			Assert.That(catalog.Bundles.Any(b => b.Name.StartsWith("auto_", StringComparison.Ordinal)), Is.True, "自動バンドルがありません");
			Assert.That(catalog.Bundles.Any(b => b.Name == "shaders"), Is.True, "シェーダーのバンドルがありません");
			Assert.That(catalog.Bundles.Any(b => b.Scene), Is.True, "シーンのバンドルがありません");
			Assert.That(catalog.Bundles.Where(b => b.Name.Contains("textures")).All(b => b.Encrypted), Is.True, "暗号化の指定が効いていません");
			Assert.That(catalog.Entries.Count(e => e.Key == "greeting"), Is.EqualTo(2), "読み分けのエントリが 2 つありません");

			foreach (var package in new[] { "dlc_sound", "dlc_fx" })
			{
				var dlc = ReadCatalog(root, package);
				Assert.That(dlc.Bundles, Is.Not.Empty, package + " にバンドルがありません");
				Assert.That(dlc.DependsOn.Any(d => d.Package == "base"), Is.True, package + " が base に依存していません");
			}
			// 本体の目録は DLC のバンドルを含まない
			var dlcNames = ReadCatalog(root, "dlc_fx").Bundles.Select(b => b.Name).ToHashSet();
			Assert.That(catalog.Bundles.Any(b => dlcNames.Contains(b.Name)), Is.False);
		}

		[UnityTest]
		public IEnumerator LoadsEveryEntryAndClosesAfterOwnerIsDestroyed()
		{
			var root = Root();
			var catalog = ReadCatalog(root, "base");
			Initialize(root);
			AssetLoader.SetVariant("locale", "ja");
			var owner = new GameObject("owner");

			var keys = catalog.Entries
				.Where(e => !catalog.Bundles[e.Bundle].Scene)
				.Select(e => e.Key)
				.Distinct()
				.ToArray();
			var tasks = keys.Select(key => AssetLoader.LoadAsync<Object>(key, owner).AsTask()).ToArray();
			var all = Task.WhenAll(tasks);
			yield return WaitUntil(() => all.IsCompleted, 60, "読み終わりません");
			if (all.IsFaulted)
			{
				throw all.Exception.InnerException;
			}
			Assert.That(all.Result, Has.All.Not.Null);
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(keys.Length));
			Assert.That(AssetLoader.BundlesOpened, Is.EqualTo(AssetLoader.OpenBundleCount), "同じバンドルを二重に開いています");

			Object.Destroy(owner);
			yield return null;
			yield return null;
			Assert.That(AssetLoader.LeaseCount, Is.Zero, "持ち主の破棄で手放されません");
			yield return WaitUntil(() => AssetLoader.OpenBundleCount == 0, 10, "猶予が過ぎても閉じません");
		}

		[UnityTest]
		public IEnumerator MergesSameKeyAndReturnsLoadedSynchronously()
		{
			var root = Root();
			var key = FirstKey(ReadCatalog(root, "base"), "Texture2D");
			Initialize(root);
			var owner = new GameObject("owner");

			var first = AssetLoader.LoadAsync<Texture2D>(key, owner);
			var second = AssetLoader.LoadAsync<Texture2D>(key, owner);
			Texture2D a = null;
			Texture2D b = null;
			yield return Wait(first, value => a = value);
			yield return Wait(second, value => b = value);
			Assert.That(a, Is.Not.Null);
			Assert.That(b, Is.SameAs(a));
			Assert.That(AssetLoader.AssetsRead, Is.EqualTo(1), "合流していません");

			var third = AssetLoader.LoadAsync<Texture2D>(key, owner);
			Assert.That(third.IsCompletedSuccessfully, Is.True, "読み込み済みなのにその場で返りません");
			Assert.That(third.Result, Is.SameAs(a));
			Object.Destroy(owner);
		}

		[UnityTest]
		public IEnumerator ReusesBundleWithinUnloadDelay()
		{
			var root = Root();
			var key = FirstKey(ReadCatalog(root, "base"), "Texture2D");
			Initialize(root, unloadDelay: 5);

			var scopeA = new AssetScope("A");
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, scopeA), _ => { });
			var opened = AssetLoader.BundlesOpened;
			scopeA.Dispose();
			yield return null;

			var scopeB = new AssetScope("B");
			var again = AssetLoader.LoadAsync<Texture2D>(key, scopeB);
			Assert.That(again.IsCompletedSuccessfully, Is.True, "猶予の間なのに読み直しています");
			Assert.That(AssetLoader.BundlesOpened, Is.EqualTo(opened), "猶予の間なのに開き直しています");
			scopeB.Dispose();
		}

		[UnityTest]
		public IEnumerator ReleasesInactiveObjectAndComponentOwners()
		{
			var root = Root();
			var key = FirstKey(ReadCatalog(root, "base"), "Texture2D");
			Initialize(root);

			// 一度も有効にならなかった GameObject は OnDestroy が呼ばれない。見回りで拾う
			var inactive = new GameObject("inactive");
			inactive.SetActive(false);
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, inactive), _ => { });
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(1));
			Object.Destroy(inactive);
			yield return null;
			yield return null;
			Assert.That(AssetLoader.LeaseCount, Is.Zero, "有効にならなかった GameObject の破棄で手放されません");

			var holder = new GameObject("holder");
			var component = holder.AddComponent<AudioSource>();
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, component), _ => { });
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(1));
			Object.Destroy(component);
			yield return null;
			yield return null;
			Assert.That(AssetLoader.LeaseCount, Is.Zero, "Component の破棄で手放されません");
			Object.Destroy(holder);
		}

		[UnityTest]
		public IEnumerator CancelsWhenOwnerIsDestroyedDuringLoad()
		{
			var root = Root();
			var key = FirstKey(ReadCatalog(root, "base"), "GameObject");
			Initialize(root);
			var owner = new GameObject("owner");

			var task = AssetLoader.LoadAsync<GameObject>(key, owner).AsTask();
			Object.Destroy(owner);
			yield return WaitUntil(() => task.IsCompleted, 10, "終わりません");
			Assert.That(task.IsCanceled || task.Exception?.InnerException is OperationCanceledException, Is.True,
				"取り消しになりません: " + task.Status);
			Assert.That(AssetLoader.LeaseCount, Is.Zero);
		}

		[UnityTest]
		public IEnumerator CancelsByToken()
		{
			var root = Root();
			Initialize(root);
			var scope = new AssetScope();
			using var source = new CancellationTokenSource();

			var task = AssetLoader.LoadAsync<Object>("cube", scope, new AssetLoadOptions { Cancellation = source.Token }).AsTask();
			source.Cancel();
			yield return WaitUntil(() => task.IsCompleted, 10, "終わりません");
			Assert.That(task.IsCanceled || task.Exception?.InnerException is OperationCanceledException, Is.True,
				"取り消しになりません: " + task.Status);
			Assert.That(AssetLoader.LeaseCount, Is.Zero);
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator PreloadScopeThenLoadReturnsSynchronously()
		{
			var root = Root();
			var keys = ReadCatalog(root, "base").Entries
				.Where(e => e.Variants.Length == 0 && e.Type != "SceneAsset")
				.Select(e => e.Key)
				.Take(8)
				.ToArray();
			Initialize(root);

			AssetScope scope = null;
			yield return Wait(AssetLoader.PreloadScopeAsync(keys), value => scope = value);
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(keys.Length));
			foreach (var key in keys)
			{
				var loaded = AssetLoader.LoadAsync<Object>(key, scope);
				Assert.That(loaded.IsCompletedSuccessfully, Is.True, "先読みしたのにその場で返りません: " + key);
			}
			scope.Dispose();
			Assert.That(AssetLoader.LeaseCount, Is.Zero);
		}

		[UnityTest]
		public IEnumerator InstantiateMakesInstanceTheOwner([Values] AssetInstantiation instantiation)
		{
			var root = Root();
			var key = FirstKey(ReadCatalog(root, "base"), "GameObject");
			Initialize(root);

			GameObject instance = null;
			yield return Wait(AssetLoader.InstantiateAsync(key, null, new AssetLoadOptions { Instantiation = instantiation }), value => instance = value);
			Assert.That(instance, Is.Not.Null);
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(1), "インスタンスが持ち主になっていません");
			Object.Destroy(instance);
			yield return null;
			yield return null;
			Assert.That(AssetLoader.LeaseCount, Is.Zero);
		}

		[UnityTest]
		public IEnumerator KeepObjectsSurvivesUnload()
		{
			var root = Root();
			var key = FirstKey(ReadCatalog(root, "base"), "Texture2D");
			Initialize(root, unloadDelay: -1);

			var destroyScope = new AssetScope();
			Texture2D destroyed = null;
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, destroyScope), value => destroyed = value);
			destroyScope.Dispose();
			AssetLoader.UnloadUnused();
			Assert.That(AssetLoader.OpenBundleCount, Is.Zero);
			Assert.That(destroyed == null, Is.True, "破棄する指定なのに残っています");

			var keepScope = new AssetScope();
			Texture2D kept = null;
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, keepScope,
				new AssetLoadOptions { UnloadObjects = AssetUnloadObjects.Keep }), value => kept = value);
			keepScope.Dispose();
			AssetLoader.UnloadUnused();
			Assert.That(AssetLoader.OpenBundleCount, Is.Zero);
			Assert.That(kept != null, Is.True, "残す指定なのに破棄されています");
			// 残したものはライブラリからは解放しない。利用者が解放する
			Resources.UnloadAsset(kept);
		}

		[UnityTest]
		public IEnumerator EncryptedBundlesNeedTheKey()
		{
			var root = Root();
			var key = FirstKey(ReadCatalog(root, "base"), "Texture2D");
			AssetLoader.Initialize(new AssetchelSetup { BuiltinRoot = root });
			var scope = new AssetScope();
			var withoutKey = AssetLoader.LoadAsync<Texture2D>(key, scope).AsTask();
			LogAssert.ignoreFailingMessages = true;
			yield return WaitUntil(() => withoutKey.IsCompleted, 10, "終わりません");
			LogAssert.ignoreFailingMessages = false;
			Assert.That(withoutKey.IsFaulted, Is.True, "鍵が無いのに暗号化したバンドルが読めています");
			scope.Dispose();
			AssetLoader.Shutdown();

			Initialize(root);
			scope = new AssetScope();
			Texture2D texture = null;
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, scope), value => texture = value);
			Assert.That(texture, Is.Not.Null);
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator SelectsEntryByVariant()
		{
			var root = Root();
			Initialize(root);
			var scope = new AssetScope();

			AssetLoader.SetVariant("locale", "ja");
			TextAsset ja = null;
			yield return Wait(AssetLoader.LoadAsync<TextAsset>("greeting", scope), value => ja = value);
			AssetLoader.SetVariant("locale", "en");
			TextAsset en = null;
			yield return Wait(AssetLoader.LoadAsync<TextAsset>("greeting", scope), value => en = value);
			Assert.That(ja.text, Is.EqualTo("こんにちは"));
			Assert.That(en.text, Is.EqualTo("Hello"));
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator DownloadsOnLoadAndTryCacheLoadDoesNot()
		{
			var root = Root();
			var textureKey = FirstKey(ReadCatalog(root, "base"), "Texture2D");
			var cache = TestPaths.Project(Path.Combine("AssetchelCache", "assetchel"));
			if (Directory.Exists(cache))
			{
				Directory.Delete(cache, true);
			}
			Directory.CreateDirectory(cache);
			// 目録だけ手元に置き、バンドルは配信から取る
			foreach (var file in Directory.GetFiles(root).Where(f => f.EndsWith(".json") || f.EndsWith(".version")))
			{
				File.Copy(file, Path.Combine(cache, Path.GetFileName(file)));
			}
			// 手で置いた目録には版の記録が無く、ビルドしたアプリでは捨てられるので、版を比べない
			AssetLoader.AppVersionOverride = () => null;

			using var server = new LocalFileServer(root);
			AssetLoader.Initialize(new AssetchelSetup
			{
				CacheRoot = cache,
				RemoteBaseUrl = server.BaseUrl,
				Crypto = new TestCrypto(),
			});
			var scope = new AssetScope();

			Assert.That(AssetLoader.IsDownloaded(textureKey), Is.False);
			AssetLoadResult<Texture2D> tried = default;
			yield return Wait(AssetLoader.TryCacheLoadAsync<Texture2D>(textureKey, scope), value => tried = value);
			Assert.That(tried.IsLoaded, Is.False, "手元に無いのに読めたことになっています");
			Assert.That(server.Requests, Is.Zero, "TryCacheLoadAsync が通信しています");

			var denied = AssetLoader.LoadAsync<Object>("cube", scope,
				new AssetLoadOptions { DownloadOnLoad = AssetDownloadOnLoad.Deny }).AsTask();
			Assert.That(denied.IsFaulted && denied.Exception.InnerException is AssetNotDownloadedException, Is.True);

			Texture2D texture = null;
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(textureKey, scope), value => texture = value);
			Assert.That(texture, Is.Not.Null);
			Assert.That(AssetLoader.BundlesDownloaded, Is.GreaterThanOrEqualTo(1));
			Assert.That(AssetLoader.IsDownloaded(textureKey), Is.True);

			yield return Wait(AssetLoader.TryCacheLoadAsync<Texture2D>(textureKey, scope), value => tried = value);
			Assert.That(tried.IsLoaded, Is.True);
			Assert.That(tried.Asset, Is.SameAs(texture));
			scope.Dispose();
		}
	}
}