using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Assetchel.Testing;
using Assetchel;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using static Assetchel.Tests.AssetchelCoreTests;

namespace Assetchel.Tests
{
	/// <summary>
	/// Assetchel の参照・シーン・生データ・パッケージ・更新・エラーの扱いを通す。
	/// </summary>
	/// <remarks>
	/// 更新のテストは <c>AssetchelBuild/StandaloneWindows64/development-v2</c>（英語のあいさつだけを変えて焼いたもの）を使う。
	/// </remarks>
	[PrebuildSetup(typeof(AssetchelFixtureSetup))]
	public sealed class AssetchelFeatureTests
	{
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
			AssetLoader.DevelopmentFaults = null;
			AssetLoader.ErrorHandler = null;
		}

		static string CacheRoot(string name)
		{
			var cache = TestPaths.Project(Path.Combine("AssetchelCache", "assetchel-" + name));
			if (Directory.Exists(cache))
			{
				Directory.Delete(cache, true);
			}
			Directory.CreateDirectory(cache);
			return cache;
		}

		/// <summary>配信から取る形で初期化する。手元には何も無い。</summary>
		static void InitializeRemote(LocalFileServer server, string cache, AssetchelTuning tuning = null)
		{
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				CacheRoot = cache,
				RemoteBaseUrl = server.BaseUrl,
				Crypto = new TestCrypto(),
				Tuning = tuning,
			}).AsTask();
			// 目録の取得は Awaitable で進むので、ここではフレームを進めずに待てない。呼ぶ側で待つ
			s_Initializing = task;
		}

		static Task s_Initializing;

		static IEnumerator WaitInitialized()
		{
			yield return WaitUntil(() => s_Initializing.IsCompleted, 20, "初期化が終わりません");
			if (s_Initializing.IsFaulted)
			{
				throw s_Initializing.Exception.InnerException;
			}
		}

		static IEnumerator Wait(ValueTask task)
		{
			var awaited = task.AsTask();
			yield return WaitUntil(() => awaited.IsCompleted, 30, "終わりません");
			if (awaited.IsFaulted)
			{
				throw awaited.Exception.InnerException;
			}
		}

		[UnityTest]
		public IEnumerator LoadsByAssetRefAndFollowsVariant()
		{
			var root = Root();
			var catalog = ReadCatalog(root, "base");
			Initialize(root);
			var scope = new AssetScope();
			var texture = catalog.Entries.First(e => e.Type == "Texture2D");

			Texture2D loaded = null;
			yield return AssetchelCoreTests.Wait(
				AssetLoader.LoadAsync(new AssetRef<Texture2D>(texture.Key), scope),
				value => loaded = value);
			Assert.That(loaded, Is.Not.Null);

			// 参照はキーなので、英語に切り替えていれば英語を読む
			AssetLoader.SetVariant("locale", "en");
			TextAsset greeting = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync(new AssetRef<TextAsset>("greeting"), scope), value => greeting = value);
			Assert.That(greeting.text, Is.EqualTo("Hello"));
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator LoadsSceneAndReleasesWhenUnloaded()
		{
			var root = Root();
			Initialize(root);

			Scene scene = default;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadSceneAsync("AssetchelTest", LoadSceneMode.Additive), value => scene = value);
			Assert.That(scene.IsValid() && scene.isLoaded, Is.True, "シーンが読めていません");
			Assert.That(scene.GetRootGameObjects().Any(go => go.name == "AssetchelSceneMarker"), Is.True);
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(1), "シーンが持ち主になっていません");

			var unloading = SceneManager.UnloadSceneAsync(scene);
			yield return WaitUntil(() => unloading.isDone, 10, "シーンを閉じられません");
			yield return null;
			Assert.That(AssetLoader.LeaseCount, Is.Zero, "シーンを閉じても手放されません");
		}

		[UnityTest]
		public IEnumerator LoadsEncryptedRawDataAndPath()
		{
			var root = Root();
			Initialize(root);
			var scope = new AssetScope();
			var original = File.ReadAllBytes(TestPaths.Project(Path.Combine("RawContent", "sphere.obj")));

			byte[] bytes = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadRawAsync("sphere", scope), value => bytes = value);
			Assert.That(bytes, Is.EqualTo(original), "復号した中身が元と違います");

			string path = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.GetRawPathAsync("clip", scope), value => path = value);
			Assert.That(File.Exists(path), Is.True);
			Assert.That(File.ReadAllBytes(path),
				Is.EqualTo(File.ReadAllBytes(TestPaths.Project(Path.Combine("RawContent", "clip.bin")))));
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator AddsAndRemovesPackages()
		{
			var root = Root();
			Initialize(root);
			var source = AssetPackageSource.Local(root);

			yield return Wait(AssetLoader.AddPackageAsync("dlc_sound", source));
			yield return Wait(AssetLoader.AddPackageAsync("dlc_fx", source));
			Assert.That(AssetLoader.Packages, Is.EquivalentTo(new[] { "base", "dlc_sound", "dlc_fx" }));

			var scope = new AssetScope();
			AudioClip clip = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<AudioClip>("tone_440_1s", scope), value => clip = value);
			Assert.That(clip, Is.Not.Null);
			var fxKey = ReadCatalog(root, "dlc_fx").Entries.First().Key;
			GameObject fx = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<GameObject>(fxKey, scope), value => fx = value);
			Assert.That(fx, Is.Not.Null, "DLC のプレハブが本体のバンドルを使って読めません");

			Assert.Throws<InvalidOperationException>(() => AssetLoader.RemovePackage("base"), "依存されているのに外せています");
			Assert.Throws<InvalidOperationException>(() => AssetLoader.RemovePackage("dlc_sound"), "読んだものが残っているのに外せています");
			scope.Dispose();
			AssetLoader.RemovePackage("dlc_sound");
			AssetLoader.RemovePackage("dlc_fx");
			Assert.That(AssetLoader.Packages, Is.EquivalentTo(new[] { "base" }));

			var missing = AssetLoader.LoadAsync<AudioClip>("tone_440_1s", new AssetScope()).AsTask();
			Assert.That(missing.IsFaulted && missing.Exception.InnerException is AssetKeyNotFoundException, Is.True);
		}

		[UnityTest]
		public IEnumerator DownloadsPackageAndCleansCache()
		{
			var root = Root();
			var cache = CacheRoot("download");
			using var server = new LocalFileServer(root);
			InitializeRemote(server, cache);
			yield return WaitInitialized();

			var size = AssetLoader.GetDownloadSize("base");
			Assert.That(size, Is.GreaterThan(0));
			var reports = new List<AssetDownloadProgress>();
			yield return Wait(AssetLoader.DownloadAsync("base", default, new Progress(reports)));
			Assert.That(AssetLoader.GetDownloadSize("base"), Is.Zero);
			Assert.That(reports, Is.Not.Empty);
			Assert.That(reports.Last().Bytes, Is.EqualTo(size));

			File.WriteAllText(Path.Combine(cache, "stale_0123456789abcdef.bundle"), "stale");
			Assert.That(AssetLoader.CleanCache(), Is.EqualTo(1));
			Assert.That(AssetLoader.CleanCache(), Is.Zero);
		}

		sealed class Progress : IProgress<AssetDownloadProgress>
		{
			readonly List<AssetDownloadProgress> m_Reports;

			public Progress(List<AssetDownloadProgress> reports)
			{
				m_Reports = reports;
			}

			public void Report(AssetDownloadProgress value)
			{
				m_Reports.Add(value);
			}
		}

		[UnityTest]
		public IEnumerator AppliesUpdateWhenChangedBundlesAreFree()
		{
			var v1 = Root();
			var v2 = Path.Combine(Path.GetDirectoryName(v1), "development-v2");
			if (!File.Exists(Path.Combine(v2, "base.version")))
			{
				Assert.Fail("更新の試験用の出力がありません: " + v2);
			}
			var cache = CacheRoot("update");
			using var server = new LocalFileServer(v1);
			InitializeRemote(server, cache);
			yield return WaitInitialized();
			AssetLoader.SetVariant("locale", "en");

			var held = new AssetScope("held");
			var textureKey = ReadCatalog(v1, "base").Entries.First(e => e.Type == "Texture2D").Key;
			Texture2D texture = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Texture2D>(textureKey, held), value => texture = value);
			var greetingScope = new AssetScope("greeting");
			TextAsset greeting = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<TextAsset>("greeting", greetingScope), value => greeting = value);
			Assert.That(greeting.text, Is.EqualTo("Hello"));

			server.Root = v2;
			AssetchelUpdateInfo info = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.CheckUpdateAsync(), value => info = value);
			Assert.That(info.HasUpdate, Is.True);
			Assert.That(info.DownloadBytes, Is.GreaterThan(0));

			Assert.Throws<InvalidOperationException>(() => AssetLoader.ApplyUpdate(), "変わるバンドルを使っているのに適用できています");
			greetingScope.Dispose();
			var opened = AssetLoader.BundlesOpened;
			AssetLoader.ApplyUpdate();

			// 変わらないバンドルは開いたまま引き継ぐ
			var again = AssetLoader.LoadAsync<Texture2D>(textureKey, held);
			Assert.That(again.IsCompletedSuccessfully, Is.True, "変わらないバンドルが引き継がれていません");
			Assert.That(again.Result, Is.SameAs(texture));

			var after = new AssetScope("after");
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<TextAsset>("greeting", after), value => greeting = value);
			Assert.That(greeting.text, Is.EqualTo("Hello v2"));
			Assert.That(AssetLoader.BundlesOpened, Is.EqualTo(opened + 1));
			Assert.That(File.ReadAllText(Path.Combine(cache, "base.version")).Trim(), Is.EqualTo(info.RemoteHash));
			after.Dispose();
			held.Dispose();
		}

		[UnityTest]
		public IEnumerator RetriesThenFailsAndReportsErrors()
		{
			var root = Root();
			var cache = CacheRoot("retry");
			using var server = new LocalFileServer(root);
			var tuning = new AssetchelTuning
			{
				Retry = new AssetRetryOptions { MaxCount = 2, InitialDelaySeconds = 0.05f, DelayMultiplier = 1, MaxDelaySeconds = 1 },
				DownloadErrors = AssetErrorHandling.Retry,
			};
			InitializeRemote(server, cache, tuning);
			yield return WaitInitialized();

			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503 };
				var task = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
				yield return WaitUntil(() => task.IsCompleted, 10, "終わりません");
				Assert.That(task.IsFaulted, Is.True);
				// cube は複数のバンドルを取る。どれかが再試行を使い切って失敗すると、待つ者がいなくなった残りは再試行しないので、
				// 3 回目まで行くファイルは取得の順番で決まる
				var downloads = errors.Where(e => e.Kind == AssetchelErrorKind.Download).GroupBy(e => e.Subject).ToArray();
				Assert.That(downloads.Any(g => g.Select(e => e.WillRetry).SequenceEqual(new[] { true, true, false })), Is.True,
					"1 回 + 再試行 2 回で失敗したファイルがありません");
				Assert.That(downloads.All(g => g.Count() <= 3), Is.True, "再試行の回数を超えています");
				Assert.That(downloads.SelectMany(g => g).All(e => e.ResponseCode == 503), Is.True);

				// 4xx は再試行しない
				errors.Clear();
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 404 };
				task = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
				yield return WaitUntil(() => task.IsCompleted, 10, "終わりません");
				Assert.That(task.IsFaulted, Is.True);
				var notFound = errors.Where(e => e.Kind == AssetchelErrorKind.Download).ToArray();
				Assert.That(notFound, Is.Not.Empty);
				Assert.That(notFound.All(e => !e.WillRetry && e.ResponseCode == 404), Is.True, "4xx を再試行しています");
				Assert.That(notFound.GroupBy(e => e.Subject).All(g => g.Count() == 1), Is.True, "同じファイルを 2 回取りに行っています");
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator AsksHandlerAndRetriesWhenAllowed()
		{
			var root = Root();
			var cache = CacheRoot("ask");
			using var server = new LocalFileServer(root);
			var tuning = new AssetchelTuning
			{
				Retry = new AssetRetryOptions { MaxCount = 0 },
				DownloadErrors = AssetErrorHandling.Ask,
			};
			InitializeRemote(server, cache, tuning);
			yield return WaitInitialized();

			var asked = new List<string>();
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 500 };
			AssetLoader.ErrorHandler = async error =>
			{
				asked.Add(error.Subject);
				await Task.Yield();
				// 直ったことにして取り直させる
				AssetLoader.DevelopmentFaults = null;
				return true;
			};
			var scope = new AssetScope();
			Object cube = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Object>("cube", scope), value => cube = value);
			Assert.That(cube, Is.Not.Null);
			// 失敗したファイルごとに 1 回ずつ問い合わせる
			Assert.That(asked, Is.Not.Empty);
			Assert.That(asked, Is.Unique);
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator RedownloadsCorruptedBundle()
		{
			var root = Root();
			var cache = CacheRoot("corrupt");
			using var server = new LocalFileServer(root);
			InitializeRemote(server, cache);
			yield return WaitInitialized();
			var scope = new AssetScope();
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Object>("cube", scope), _ => { });
			scope.Dispose();
			AssetLoader.UnloadUnused();
			AssetLoader.Shutdown();

			// 手元のバンドルを壊す
			var catalog = ReadCatalog(root, "base");
			var bundle = catalog.Bundles.First(b => b.Name.Contains("models"));
			var file = Directory.GetFiles(cache).First(f => Path.GetFileName(f).StartsWith(bundle.Name + "_", StringComparison.Ordinal));
			File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4 });

			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				InitializeRemote(server, cache);
				yield return WaitInitialized();
				scope = new AssetScope();
				Object cube = null;
				LogAssert.ignoreFailingMessages = true;
				yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Object>("cube", scope), value => cube = value);
				LogAssert.ignoreFailingMessages = false;
				Assert.That(cube, Is.Not.Null, "壊れたバンドルを取り直して読めていません");
				Assert.That(errors.Any(e => e.Kind == AssetchelErrorKind.OpenBundle && e.WillRetry), Is.True);
				Assert.That(AssetLoader.BundlesDownloaded, Is.EqualTo(1));
				scope.Dispose();
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator WebModeOpensFromUrl()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				RemoteBaseUrl = server.BaseUrl,
				WebMode = true,
			}).AsTask();
			yield return WaitUntil(() => task.IsCompleted, 20, "初期化が終わりません");
			if (task.IsFaulted)
			{
				throw task.Exception.InnerException;
			}
			var scope = new AssetScope();
			Object cube = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Object>("cube", scope), value => cube = value);
			Assert.That(cube, Is.Not.Null);
			Assert.That(AssetLoader.IsDownloaded("cube"), Is.False, "WebGL の形では手元に置かない");
			var cached = AssetLoader.TryCacheLoadAsync<Object>("cube", scope);
			Assert.That(cached.IsCompletedSuccessfully && cached.Result.IsLoaded, Is.True, "読み込み済みなのにその場で返りません");

			var texture = ReadCatalog(root, "base").Entries.First(e => e.Type == "Texture2D").Key;
			var encrypted = AssetLoader.LoadAsync<Texture2D>(texture, scope).AsTask();
			LogAssert.ignoreFailingMessages = true;
			yield return WaitUntil(() => encrypted.IsCompleted, 10, "終わりません");
			LogAssert.ignoreFailingMessages = false;
			Assert.That(encrypted.IsFaulted, Is.True, "WebGL の形で暗号化したバンドルが開けています");
			scope.Dispose();
		}

		[Test]
		public void RuntimeConfigResolvesPlatformOverride()
		{
			var config = ScriptableObject.CreateInstance<AssetchelRuntimeConfig>();
			config.Default.ReadConcurrency = 16;
			config.Overrides = new[]
			{
				new AssetchelRuntimeConfig.PlatformOverride
				{
					Platform = RuntimePlatform.Android,
					Tuning = new AssetchelTuning { ReadConcurrency = 4 },
				},
			};
			Assert.That(config.Resolve(RuntimePlatform.WindowsPlayer).ReadConcurrency, Is.EqualTo(16));
			Assert.That(config.Resolve(RuntimePlatform.Android).ReadConcurrency, Is.EqualTo(4));
			Object.DestroyImmediate(config);
		}
	}
}