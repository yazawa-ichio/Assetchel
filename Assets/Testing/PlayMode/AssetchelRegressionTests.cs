using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Assetchel.Testing;
using Assetchel;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using static Assetchel.Tests.AssetchelCoreTests;

namespace Assetchel.Tests
{
	/// <summary>
	/// 見つかった不具合が戻らないことを確かめる。規則の残り、生データの待ちの取り消し、隠しコンポーネントの破棄、
	/// 閉じる順番待ちからの読み直し、更新の後の DLC の依存を通す。
	/// </summary>
	[PrebuildSetup(typeof(AssetchelFixtureSetup))]
	public sealed class AssetchelRegressionTests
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
			AssetLoader.AppVersionOverride = null;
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

		static IEnumerator InitializeRemote(LocalFileServer server, string cache, AssetchelTuning tuning)
		{
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				CacheRoot = cache,
				RemoteBaseUrl = server.BaseUrl,
				Crypto = new TestCrypto(),
				Tuning = tuning,
			}).AsTask();
			yield return WaitUntil(() => task.IsCompleted, 20, "Initialization did not finish");
			if (task.IsFaulted)
			{
				throw task.Exception.InnerException;
			}
		}

		static IEnumerator Finish(Task task)
		{
			yield return WaitUntil(() => task.IsCompleted, 30, "Did not finish");
		}

		[UnityTest]
		public IEnumerator PolicyOfFailedLoadDoesNotStick()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("policy"), new AssetchelTuning
			{
				DownloadErrors = AssetErrorHandling.Retry,
				Retry = new AssetRetryOptions { MaxCount = 1, ExplicitCount = 1, InitialDelaySeconds = 0.01f, DelayMultiplier = 1, MaxDelaySeconds = 0.01f },
			});
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503, UrlContains = "models" };
				var failFast = AssetLoader.LoadAsync<Object>("cube", new AssetScope(), new AssetLoadOptions { ErrorHandling = AssetErrorHandling.Fail }).AsTask();
				yield return Finish(failFast);
				Assert.That(failFast.IsFaulted, Is.True);
				var first = errors.Count(e => e.Kind == AssetchelErrorKind.Download && e.Subject.Contains("models"));
				Assert.That(first, Is.EqualTo(1), "The first load should not retry");

				// 後の読み込みは自分の規則（既定の再試行）で取る。先の失敗した読み込みの規則を引き継がない
				var retried = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
				yield return Finish(retried);
				var second = errors.Where(e => e.Kind == AssetchelErrorKind.Download && e.Subject.Contains("models")).Skip(first).ToArray();
				Assert.That(second.Length, Is.EqualTo(2), "The later load did not use its own retry rule");
				Assert.That(second[0].WillRetry, Is.True);
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator RawWaitStopsOnCancelAndOwnerDestroyWhileOffline()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("raw-cancel"), new AssetchelTuning { DownloadErrors = AssetErrorHandling.Retry });
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				// 未接続の間は数えずに待ち続ける。取り消しと持ち主の破棄では待つのをやめる
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { Offline = true, DownloadFailureRate = 1, ForcedStatus = 0 };
				using var cancellation = new CancellationTokenSource();
				var cancelled = AssetLoader.LoadRawAsync("sphere", new AssetScope(), new AssetLoadOptions { Cancellation = cancellation.Token }).AsTask();
				var scope = new AssetScope();
				var abandoned = AssetLoader.LoadRawAsync("clip", scope).AsTask();
				yield return WaitUntil(() => errors.Count >= 2, 10, "No error reported");
				Assert.That(cancelled.IsCompleted || abandoned.IsCompleted, Is.False, "Gave up while offline");

				cancellation.Cancel();
				scope.Dispose();
				yield return Finish(cancelled);
				yield return Finish(abandoned);
				Assert.That(cancelled.IsCanceled || cancelled.Exception?.InnerException is OperationCanceledException, Is.True, "Cancellation did not stop the wait");
				Assert.That(abandoned.IsCanceled || abandoned.Exception?.InnerException is OperationCanceledException, Is.True, "Destroying the owner did not stop the wait");
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator AnchorDestroyedByUserDoesNotBreakClosing()
		{
			var root = Root();
			Initialize(root);
			var keys = ReadCatalog(root, "base").Entries
				.Where(e => e.Type == "Texture2D" && e.Variants.Length == 0)
				.Select(e => e.Key)
				.Take(2)
				.ToArray();
			Assume.That(keys.Length, Is.EqualTo(2), "Two textures are needed");

			var first = new AssetScope("first");
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(keys[0], first), _ => { });
			// 利用側が DontDestroyOnLoad のものをまとめて消した
			foreach (var anchor in Resources.FindObjectsOfTypeAll<RuntimeAssetchel>())
			{
				Object.Destroy(anchor.gameObject);
			}
			yield return null;

			var second = new AssetScope("second");
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(keys[1], second), _ => { });
			Assert.That(AssetLoader.AnchoredCount, Is.EqualTo(2), "The references were not restored");

			first.Dispose();
			second.Dispose();
			yield return WaitUntil(() => AssetLoader.OpenBundleCount == 0, 10, "Bundles were not closed");
		}

		[UnityTest]
		public IEnumerator ReloadWhileQueuedToCloseKeepsTheGrace()
		{
			var root = Root();
			var key = ReadCatalog(root, "base").Entries.First(e => e.Type == "Texture2D" && e.Variants.Length == 0).Key;
			Initialize(root, 0.3f);
			// 閉じる段を止めて、猶予が過ぎたバンドルを順番待ちのままにする
			AssetLoader.Tuning.UnloadConcurrency = 0;

			var first = new AssetScope("first");
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, first), _ => { });
			first.Dispose();
			var until = Time.realtimeSinceStartup + 0.6f;
			while (Time.realtimeSinceStartup < until)
			{
				yield return null;
			}

			var second = new AssetScope("second");
			var reloaded = AssetLoader.LoadAsync<Texture2D>(key, second);
			Assert.That(reloaded.IsCompletedSuccessfully, Is.True, "The bundle should still be open");
			second.Dispose();
			AssetLoader.Tuning.UnloadConcurrency = 32;
			yield return null;
			yield return null;

			// 手放し直したので、猶予が過ぎるまでは開いたまま
			var third = new AssetScope("third");
			var again = AssetLoader.LoadAsync<Texture2D>(key, third);
			Assert.That(again.IsCompletedSuccessfully, Is.True, "Closed without waiting for the grace period");
			third.Dispose();
		}

		[UnityTest]
		public IEnumerator ShutdownInsideContinuationCancelsTheRest()
		{
			var root = Root();
			var key = ReadCatalog(root, "base").Entries.First(e => e.Type == "Texture2D" && e.Variants.Length == 0).Key;
			Initialize(root);
			var scope = new AssetScope();
			// 同じキーと型なので 1 つの読み込みに合流し、同じフレームで続けて渡される
			var first = AssetLoader.LoadAsync<Texture2D>(key, scope);
			var second = AssetLoader.LoadAsync<Texture2D>(key, scope).AsTask();
			var stopped = ShutdownAfter(first);
			yield return WaitUntil(() => stopped.IsCompleted && second.IsCompleted, 30, "Did not finish");
			Assert.That(stopped.IsCompletedSuccessfully, Is.True, "Shutdown inside the continuation failed");
			Assert.That(AssetLoader.IsInitialized, Is.False);
			Assert.That(second.IsCanceled || second.Exception?.InnerException is OperationCanceledException, Is.True,
				"The result left after the shutdown should be a cancellation");
		}

		static async Task ShutdownAfter(ValueTask<Texture2D> load)
		{
			await load;
			AssetLoader.Shutdown();
		}

		[UnityTest]
		public IEnumerator RequestsCarryFixedHeadersAndHookedHeaders()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			IEnumerator InitializeAndLoad(string cache, AssetchelSetup setup)
			{
				setup.CacheRoot = CacheRoot(cache);
				setup.RemoteBaseUrl = server.BaseUrl;
				setup.Crypto = new TestCrypto();
				var task = AssetLoader.InitializeAsync(setup).AsTask();
				yield return WaitUntil(() => task.IsCompleted, 20, "Initialization did not finish");
				Assert.That(task.IsCompletedSuccessfully, Is.True, "The catalog request was refused");
				Object cube = null;
				yield return Wait(AssetLoader.LoadAsync<Object>("cube", new AssetScope()), value => cube = value);
				Assert.That(cube, Is.Not.Null, "The bundle request was refused");
				AssetLoader.Shutdown();
			}

			// ヘッダーが無ければ、サーバーは断る
			server.RequiredHeader = "X-Assetchel-Test: fixed";
			var refused = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				CacheRoot = CacheRoot("headers-none"),
				RemoteBaseUrl = server.BaseUrl,
				Tuning = new AssetchelTuning { CatalogErrors = AssetErrorHandling.Fail },
			}).AsTask();
			LogAssert.ignoreFailingMessages = true;
			yield return WaitUntil(() => refused.IsCompleted, 20, "Initialization did not finish");
			LogAssert.ignoreFailingMessages = false;
			Assert.That(refused.IsFaulted, Is.True, "The server accepted a request without the header");

			// 固定のヘッダーは、目録とバンドルの全部の要求に付く
			yield return InitializeAndLoad("headers-fixed", new AssetchelSetup
			{
				Headers = new Dictionary<string, string> { ["X-Assetchel-Test"] = "fixed" },
			});

			// 口は固定のヘッダーの後に呼ぶので、上書きできる
			server.RequiredHeader = "X-Assetchel-Test: hooked";
			yield return InitializeAndLoad("headers-hooked", new AssetchelSetup
			{
				Headers = new Dictionary<string, string> { ["X-Assetchel-Test"] = "fixed" },
				PrepareRequest = (request, info) => request.SetRequestHeader("X-Assetchel-Test", "hooked"),
			});
		}

		[Test]
		public void CertificateValidationGoesToTheHook()
		{
			AssetchelCertificateQuery received = default;
			var setup = new AssetchelSetup
			{
				ValidateCertificate = query =>
				{
					received = query;
					return query.Certificate.Length == 3;
				},
			};
			var info = new AssetchelRequestInfo(AssetchelRequestKind.Bundle, "base", "file.bundle", "bundle", "key");
			using var request = UnityWebRequest.Get("https://example.invalid/file.bundle");
			setup.Prepare(request, info);
			var handler = (AssetchelCertificateHandler)request.certificateHandler;
			Assert.That(handler.Validate(new byte[3]), Is.True);
			Assert.That(received.Url, Is.EqualTo("https://example.invalid/file.bundle"));
			Assert.That(received.Request.FileName, Is.EqualTo("file.bundle"));
			Assert.That(handler.Validate(new byte[1]), Is.False);

			// 口が投げたら受け入れない
			setup.ValidateCertificate = _ => throw new InvalidOperationException("broken hook");
			using var other = UnityWebRequest.Get("https://example.invalid/other.bundle");
			setup.Prepare(other, info);
			Assert.That(((AssetchelCertificateHandler)other.certificateHandler).Validate(new byte[3]), Is.False);
		}

		[UnityTest]
		public IEnumerator UnexpectedExceptionInStageFailsOnlyThatLoad()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				CacheRoot = CacheRoot("stage-error"),
				RemoteBaseUrl = server.BaseUrl,
				Crypto = new TestCrypto(),
				// 利用側の口が投げると、取得の段の中で例外になる
				PrepareRequest = (request, info) =>
				{
					if (info.Kind == AssetchelRequestKind.Bundle && info.Bundle.Contains("models"))
					{
						throw new InvalidOperationException("broken hook");
					}
				},
			}).AsTask();
			yield return WaitUntil(() => task.IsCompleted, 20, "Initialization did not finish");
			Assert.That(task.IsCompletedSuccessfully, Is.True);
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				var load = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
				yield return Finish(load);
				Assert.That(load.IsFaulted && load.Exception.InnerException.Message == "broken hook", Is.True, "The load did not fail with the exception");
				Assert.That(errors.Any(e => e.Kind == AssetchelErrorKind.Download && e.Exception?.Message == "broken hook"), Is.True);

				// ほかの読み込みは続けられる
				var key = ReadCatalog(root, "base").Entries.First(e => e.Type == "Texture2D" && e.Variants.Length == 0).Key;
				Texture2D texture = null;
				yield return Wait(AssetLoader.LoadAsync<Texture2D>(key, new AssetScope()), value => texture = value);
				Assert.That(texture, Is.Not.Null);
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[Test]
		public void UnfinishedVersionSwitchIsCompletedOnStart()
		{
			var v1 = Root();
			var v2 = Path.Combine(Path.GetDirectoryName(v1), "development-v2");
			if (!File.Exists(Path.Combine(v2, "base.version")))
			{
				Assert.Fail("No build output for the update test: " + v2);
			}
			var v1Hash = File.ReadAllText(Path.Combine(v1, "base.version")).Trim();
			var v2Hash = File.ReadAllText(Path.Combine(v2, "base.version")).Trim();
			// 切り替えの記録を書いた後、.version を書く前に落ちた状態を作る
			var cache = CacheRoot("switch");
			foreach (var (dir, hash) in new[] { (v1, v1Hash), (v2, v2Hash) })
			{
				var name = "base_" + hash + ".json";
				File.Copy(Path.Combine(dir, name), Path.Combine(cache, name));
			}
			File.WriteAllText(Path.Combine(cache, "base.version"), v1Hash);
			File.WriteAllText(Path.Combine(cache, "assetchel_switch.txt"), "base=" + v2Hash + "\n");
			// 手で置いた目録には版の記録が無く、ビルドしたアプリでは捨てられるので、版を比べない
			AssetLoader.AppVersionOverride = () => null;

			AssetLoader.Initialize(new AssetchelSetup
			{
				CacheRoot = cache,
				BuiltinRoot = v1,
				Crypto = new TestCrypto(),
			});
			Assert.That(File.Exists(Path.Combine(cache, "assetchel_switch.txt")), Is.False, "The record was not removed");
			Assert.That(File.ReadAllText(Path.Combine(cache, "base.version")).Trim(), Is.EqualTo(v2Hash));
			Assert.That(AssetLoader.CurrentRuntime.Registry.TryGetPackage("base", out var package), Is.True);
			Assert.That(package.CatalogHash, Is.EqualTo(v2Hash), "Started with the old version");
		}

		[Test]
		public void LocalCatalogIsDroppedWhenTheAppChanges()
		{
			var v1 = Root();
			var v2 = Path.Combine(Path.GetDirectoryName(v1), "development-v2");
			if (!File.Exists(Path.Combine(v2, "base.version")))
			{
				Assert.Fail("No build output for the update test: " + v2);
			}
			var v1Hash = File.ReadAllText(Path.Combine(v1, "base.version")).Trim();
			var v2Hash = File.ReadAllText(Path.Combine(v2, "base.version")).Trim();
			var cache = CacheRoot("app-change");
			var setup = new AssetchelSetup
			{
				CacheRoot = cache,
				BuiltinRoot = v1,
				Crypto = new TestCrypto(),
			};
			string HashInUse()
			{
				AssetLoader.Initialize(setup);
				AssetLoader.CurrentRuntime.Registry.TryGetPackage("base", out var package);
				var hash = package.CatalogHash;
				AssetLoader.Shutdown();
				return hash;
			}

			// 同じアプリなら、取得して適用した目録（v2）を使う
			AssetLoader.AppVersionOverride = () => "app 1";
			Assert.That(HashInUse(), Is.EqualTo(v1Hash));
			File.Copy(Path.Combine(v2, "base_" + v2Hash + ".json"), Path.Combine(cache, "base_" + v2Hash + ".json"));
			File.WriteAllText(Path.Combine(cache, "base.version"), v2Hash);
			Assert.That(HashInUse(), Is.EqualTo(v2Hash));

			// アプリが変わったら、手元の目録を捨てて同梱の目録（v1）で始める
			AssetLoader.AppVersionOverride = () => "app 2";
			Assert.That(HashInUse(), Is.EqualTo(v1Hash), "Started with the catalog of the previous app");
			Assert.That(File.Exists(Path.Combine(cache, "base.version")), Is.False);
		}

		[UnityTest]
		public IEnumerator CatalogFetchFollowsFaultsAndRetryRule()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				// 目録の取得にも故障の注入が効き、ファイルと同じ規則で再試行する（暗黙 1 回で計 2 回）
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503, UrlContains = "base.version" };
				var task = AssetLoader.InitializeAsync(new AssetchelSetup
				{
					CacheRoot = CacheRoot("catalog-faults"),
					RemoteBaseUrl = server.BaseUrl,
					Crypto = new TestCrypto(),
					Tuning = new AssetchelTuning
					{
						CatalogErrors = AssetErrorHandling.Retry,
						Retry = new AssetRetryOptions { MaxCount = 1, ExplicitCount = 1, InitialDelaySeconds = 0.01f, DelayMultiplier = 1, MaxDelaySeconds = 0.01f },
					},
				}).AsTask();
				yield return Finish(task);
				Assert.That(task.IsFaulted, Is.True);
				var catalog = errors.Where(e => e.Kind == AssetchelErrorKind.Catalog).ToArray();
				Assert.That(catalog.Select(e => e.Attempt), Is.EqualTo(new[] { 1, 2 }));
				Assert.That(catalog.Select(e => e.ResponseCode), Is.All.EqualTo(503));
				Assert.That(AssetLoader.IsInitialized, Is.False);
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator CatalogFetchCanBeCancelled()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DelaySeconds = 10, UrlContains = "base.version" };
			using var cancellation = new CancellationTokenSource();
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				CacheRoot = CacheRoot("catalog-cancel"),
				RemoteBaseUrl = server.BaseUrl,
				Crypto = new TestCrypto(),
			}, cancellation.Token).AsTask();
			yield return null;
			yield return null;
			cancellation.Cancel();
			yield return WaitUntil(() => task.IsCompleted, 3, "Cancellation did not stop the catalog fetch");
			Assert.That(task.IsCanceled || task.Exception?.InnerException is OperationCanceledException, Is.True);
			Assert.That(AssetLoader.IsInitialized, Is.False);
		}

		[UnityTest]
		public IEnumerator CancelledAdditiveSceneIsClosed()
		{
			var root = Root();
			Initialize(root);
			var scenes = SceneManager.sceneCount;
			using var cancellation = new CancellationTokenSource();
			var load = AssetLoader.LoadSceneAsync("AssetchelTest", LoadSceneMode.Additive, new AssetLoadOptions { Cancellation = cancellation.Token }).AsTask();
			// シーンの読み込みが始まったら取り消す
			yield return WaitUntil(() => SceneManager.sceneCount > scenes || load.IsCompleted, 30, "The scene did not start loading");
			cancellation.Cancel();
			yield return Finish(load);
			Assert.That(load.IsCanceled || load.Exception?.InnerException is OperationCanceledException, Is.True, "The load was not cancelled");
			yield return null;
			var left = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt)
				.Any(scene => scene.isLoaded && scene.GetRootGameObjects().Any(go => go.name == "AssetchelSceneMarker"));
			Assert.That(left, Is.False, "The cancelled scene is still loaded");
			Assert.That(AssetLoader.LeaseCount, Is.Zero, "The scene's bundles are still held");
		}

		[UnityTest]
		public IEnumerator DecryptedRawFileIsDeletedWhenOwnersRelease()
		{
			var root = Root();
			Initialize(root);
			var first = new AssetScope("first");
			var second = new AssetScope("second");
			string path = null;
			yield return Wait(AssetLoader.GetRawPathAsync("clip", first), value => path = value);
			Assume.That(path.StartsWith(Application.temporaryCachePath, StringComparison.Ordinal), Is.True, "The raw data is not encrypted");
			string again = null;
			yield return Wait(AssetLoader.GetRawPathAsync("clip", second), value => again = value);
			Assert.That(again, Is.EqualTo(path));

			// 使う持ち主が残っている間は消さない
			first.Dispose();
			Assert.That(File.Exists(path), Is.True, "Deleted while another owner uses it");
			second.Dispose();
			Assert.That(File.Exists(path), Is.False, "The decrypted file was left");
		}

		[UnityTest]
		public IEnumerator CancelTicketsAreReusedSafely()
		{
			var root = Root();
			var keys = ReadCatalog(root, "base").Entries
				.Where(e => e.Type == "Texture2D" && e.Variants.Length == 0)
				.Select(e => e.Key)
				.Take(2)
				.ToArray();
			Assume.That(keys.Length, Is.EqualTo(2), "Two textures are needed");
			Initialize(root);

			// 普通に終わった読み込みの記録は戻る。後から取り消しても何も起きない
			using var finished = new CancellationTokenSource();
			Texture2D first = null;
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(keys[0], new AssetScope(), new AssetLoadOptions { Cancellation = finished.Token }),
				value => first = value);
			Assert.That(first, Is.Not.Null);
			finished.Cancel();
			yield return null;

			// 戻った記録を使う次の読み込みは、自分の取り消しで止まる
			using var cancelled = new CancellationTokenSource();
			var second = AssetLoader.LoadAsync<Texture2D>(keys[1], new AssetScope(), new AssetLoadOptions { Cancellation = cancelled.Token }).AsTask();
			cancelled.Cancel();
			yield return Finish(second);
			Assert.That(second.IsCanceled || second.Exception?.InnerException is OperationCanceledException, Is.True);
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(1), "Only the first load should be held");
		}

		[UnityTest]
		public IEnumerator LowPriorityDownloadsWaitBelowThreshold()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("threshold"), new AssetchelTuning
			{
				DeferLowPriorityDownloads = true,
				LowPriorityBelow = 0,
				LowPriorityDownloadConcurrency = 1,
			});
			// 1 ファイルごとに遅らせる。しきい値より低い取得は 1 本ずつなので、全部で（ファイル数 × 遅れ）以上かかる
			const float delay = 0.1f;
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DelaySeconds = delay };
			var context = AssetLoader.CreatePredownload(new[] { "base" });
			var files = context.TotalFiles;
			Assume.That(files, Is.GreaterThan(1));
			var begin = Time.realtimeSinceStartup;
			var run = context.RunAsync(new AssetLoadOptions { Priority = -1 }).AsTask();
			// 1 本ずつ流すと、遅れのほかに 1 ファイルごとのフレームの手間も足されるので、上限には余裕を持たせる
			yield return WaitUntil(() => run.IsCompleted, 120, "Did not finish");
			Assert.That(run.IsCompletedSuccessfully, Is.True);
			Assert.That(Time.realtimeSinceStartup - begin, Is.GreaterThanOrEqualTo(files * delay * 0.9f), "Low priority downloads ran in parallel");
		}

		[UnityTest]
		public IEnumerator BuiltinRootGivenAsUrlIsRead()
		{
			// Android の StreamingAssets のように、ファイルとして列挙できない置き場を URL で渡す
			var root = Root();
			var url = new Uri(Path.GetFullPath(root)).AbsoluteUri;
			var key = ReadCatalog(root, "base").Entries.First(e => e.Type == "Texture2D" && e.Variants.Length == 0).Key;

			AssetLoader.Initialize(new AssetchelSetup { BuiltinRoot = url, Crypto = new TestCrypto() });
			Assert.That(AssetLoader.Packages, Is.EquivalentTo(new[] { "base" }));
			Assert.That(AssetLoader.IsDownloaded(key), Is.True, "The file list of the built-in root was not read");
			AssetLoader.Shutdown();

			var task = AssetLoader.InitializeAsync(new AssetchelSetup { BuiltinRoot = url, Crypto = new TestCrypto() }).AsTask();
			yield return Finish(task);
			Assert.That(task.IsCompletedSuccessfully, Is.True);
			Assert.That(AssetLoader.IsDownloaded(key), Is.True);

			// 暗号化したバンドルと生データは、ファイルとして開けないのでメモリに読んで使う
			var catalog = ReadCatalog(root, "base");
			var encryptedKey = catalog.Entries.First(e => e.Variants.Length == 0 && e.Type == "Texture2D" && catalog.Bundles[e.Bundle].Encrypted).Key;
			var scope = new AssetScope();
			Texture2D texture = null;
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(encryptedKey, scope), value => texture = value);
			Assert.That(texture, Is.Not.Null);
			var original = File.ReadAllBytes(TestPaths.Project(Path.Combine("RawContent", "sphere.obj")));
			byte[] bytes = null;
			yield return Wait(AssetLoader.LoadRawAsync("sphere", scope), value => bytes = value);
			Assert.That(bytes, Is.EqualTo(original));
			string path = null;
			yield return Wait(AssetLoader.GetRawPathAsync("sphere", scope), value => path = value);
			Assert.That(File.ReadAllBytes(path), Is.EqualTo(original), "The path should be a plain file");
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator BuiltinUrlFilesAreCopiedToCacheWhenSet()
		{
			var root = Root();
			var url = new Uri(Path.GetFullPath(root)).AbsoluteUri;
			var cache = CacheRoot("builtin-copy");
			var catalog = ReadCatalog(root, "base");
			var encryptedKey = catalog.Entries.First(e => e.Variants.Length == 0 && e.Type == "Texture2D" && catalog.Bundles[e.Bundle].Encrypted).Key;
			AssetchelSetup Setup() => new AssetchelSetup
			{
				BuiltinRoot = url,
				CacheRoot = cache,
				Crypto = new TestCrypto(),
				Tuning = new AssetchelTuning { BuiltinUrlFiles = AssetBuiltinUrlFiles.CopyToCache },
			};

			AssetLoader.Initialize(Setup());
			// 写す前でも、端末の中にあるので手元にある扱い。取得の大きさにも数えない
			Assert.That(AssetLoader.IsDownloaded(encryptedKey), Is.True);
			Assert.That(AssetLoader.GetDownloadSize("base"), Is.Zero);
			var scope = new AssetScope();
			Texture2D texture = null;
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(encryptedKey, scope), value => texture = value);
			Assert.That(texture, Is.Not.Null);
			var original = File.ReadAllBytes(TestPaths.Project(Path.Combine("RawContent", "sphere.obj")));
			byte[] bytes = null;
			yield return Wait(AssetLoader.LoadRawAsync("sphere", scope, new AssetLoadOptions { DownloadOnLoad = AssetDownloadOnLoad.Deny }), value => bytes = value);
			Assert.That(bytes, Is.EqualTo(original));
			scope.Dispose();
			var copied = Directory.GetFiles(cache).Select(Path.GetFileName).ToArray();
			Assert.That(copied.Any(name => name.StartsWith("sphere_", StringComparison.Ordinal)), Is.True, "The raw data was not copied");
			Assert.That(copied.Count(name => name.EndsWith(".bundle", StringComparison.Ordinal)), Is.GreaterThan(0), "The encrypted bundle was not copied");
			AssetLoader.Shutdown();

			// 次の初期化では、写したものをそのまま使う
			AssetLoader.Initialize(Setup());
			scope = new AssetScope();
			yield return Wait(AssetLoader.LoadAsync<Texture2D>(encryptedKey, scope), value => texture = value);
			Assert.That(texture, Is.Not.Null);
			Assert.That(AssetLoader.BundlesDownloaded, Is.Zero, "Copied again");
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator InitializesEvenIfTheCatalogCannotBeCached()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			// 置き場にファイルを置いて、ディレクトリを作れなくする
			var blocked = Path.Combine(CacheRoot("blocked-parent"), "cache");
			File.WriteAllText(blocked, "not a directory");
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				var task = AssetLoader.InitializeAsync(new AssetchelSetup
				{
					CacheRoot = blocked,
					RemoteBaseUrl = server.BaseUrl,
					Crypto = new TestCrypto(),
				}).AsTask();
				yield return Finish(task);
				Assert.That(task.IsCompletedSuccessfully, Is.True, "Initialization failed because the catalog could not be cached");
				Assert.That(errors.Any(e => e.Kind == AssetchelErrorKind.Storage), Is.True, "The storage failure was not reported");
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator MissingBuiltinFileIsReportedAsNotFound()
		{
			// 初期化の後に同梱のファイルが消えた
			var source = Root();
			var root = CacheRoot("builtin-missing");
			foreach (var file in Directory.GetFiles(source))
			{
				File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
			}
			Initialize(root);
			foreach (var bundle in Directory.GetFiles(root, "*.bundle"))
			{
				File.Delete(bundle);
			}
			var task = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
			LogAssert.ignoreFailingMessages = true;
			yield return Finish(task);
			LogAssert.ignoreFailingMessages = false;
			Assert.That(task.IsFaulted, Is.True);
			Assert.That(task.Exception.InnerException.Message, Does.Contain("file not found"));
		}

		[UnityTest]
		public IEnumerator DownloadErrorsCarryStorageState()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				// 既定の取り方
				yield return InitializeRemote(server, CacheRoot("storage-state"), new AssetchelTuning { DownloadErrors = AssetErrorHandling.Fail });
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503, UrlContains = "models" };
				yield return Finish(AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask());
				var download = errors.First(e => e.Kind == AssetchelErrorKind.Download);
				Assert.That(download.FreeStorageBytes, Is.GreaterThan(0), "The free storage was not attached");
				Assert.That(download.RequestResult, Is.Not.Null, "The request result was not attached");
				AssetLoader.Shutdown();

				// アプリが差し込んだ取り方
				errors.Clear();
				var queries = new List<AssetchelStorageQuery>();
				var task = AssetLoader.InitializeAsync(new AssetchelSetup
				{
					CacheRoot = CacheRoot("storage-provider"),
					RemoteBaseUrl = server.BaseUrl,
					Crypto = new TestCrypto(),
					Tuning = new AssetchelTuning { DownloadErrors = AssetErrorHandling.Fail },
					FreeStorageProvider = query =>
					{
						queries.Add(query);
						return 12345;
					},
				}).AsTask();
				yield return Finish(task);
				yield return Finish(AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask());
				Assert.That(errors.First(e => e.Kind == AssetchelErrorKind.Download).FreeStorageBytes, Is.EqualTo(12345));
				// 問い合わせには、置き場と、何の失敗かが入る
				var first = queries.First();
				Assert.That(first.Root, Does.EndWith("storage-provider"));
				Assert.That(first.Kind, Is.EqualTo(AssetchelErrorKind.Download));
				Assert.That(first.Subject, Does.Contain("models"));
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator DlcUsesUnusedBaseBundleAfterBaseUpdate()
		{
			var v1 = Root();
			var v2 = Path.Combine(Path.GetDirectoryName(v1), "development-v2");
			if (!File.Exists(Path.Combine(v2, "base.version")))
			{
				Assert.Fail("No build output for the update test: " + v2);
			}
			using var server = new LocalFileServer(v1);
			yield return InitializeRemote(server, CacheRoot("update-dlc"), null);
			var added = AssetLoader.AddPackageAsync("dlc_fx", AssetPackageSource.Local(v1)).AsTask();
			yield return Finish(added);
			Assert.That(added.IsCompletedSuccessfully, Is.True);

			server.Root = v2;
			AssetchelUpdateInfo info = null;
			yield return Wait(AssetLoader.CheckUpdateAsync(), value => info = value);
			Assert.That(info.HasUpdate, Is.True);
			AssetLoader.ApplyUpdate();

			// DLC から、本体のまだ使っていないバンドルに依存するものを読む
			var fxKey = ReadCatalog(v1, "dlc_fx").Entries.First().Key;
			var scope = new AssetScope();
			GameObject fx = null;
			yield return Wait(AssetLoader.LoadAsync<GameObject>(fxKey, scope), value => fx = value);
			Assert.That(fx, Is.Not.Null);
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator InitializeAsyncSurvivesAFailedShutdown()
		{
			var root = Root();
			var field = typeof(AssetLoader).GetField("s_ShuttingDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
			field.SetValue(null, Task.FromException(new InvalidOperationException("broken shutdown")));
			try
			{
				var task = AssetLoader.InitializeAsync(new AssetchelSetup { BuiltinRoot = root, Crypto = new TestCrypto() }).AsTask();
				yield return Finish(task);
				Assert.That(task.IsCompletedSuccessfully, Is.True, "The failure of the previous shutdown blocks initialization");
			}
			finally
			{
				field.SetValue(null, null);
			}
		}

		[UnityTest]
		public IEnumerator CatalogRetryWaitStopsOnCancel()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			AssetchelRetryRequest pending = null;
			AssetLoader.RetryHandler = request => pending = request;
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503 };
			using var cancellation = new CancellationTokenSource();
			try
			{
				var task = AssetLoader.InitializeAsync(new AssetchelSetup
				{
					CacheRoot = CacheRoot("catalog-cancel"),
					RemoteBaseUrl = server.BaseUrl,
					Crypto = new TestCrypto(),
					Tuning = new AssetchelTuning
					{
						CatalogErrors = AssetErrorHandling.Retry,
						Retry = new AssetRetryOptions { MaxCount = 0, ExplicitCount = 2, InitialDelaySeconds = 0.01f, DelayMultiplier = 1, MaxDelaySeconds = 0.01f },
					},
				}, cancellation.Token).AsTask();
				yield return WaitUntil(() => pending != null, 20, "The retry handler was not asked");

				// 返事をしないまま取り消す
				cancellation.Cancel();
				yield return Finish(task);
				Assert.That(task.IsCanceled || task.Exception?.InnerException is OperationCanceledException, Is.True, "Cancellation did not stop the wait");
				Assert.That(AssetLoader.IsInitialized, Is.False);
			}
			finally
			{
				AssetLoader.RetryHandler = null;
			}
		}

		[UnityTest]
		public IEnumerator ConcurrentAddOfTheSamePackageKeepsItsRoot()
		{
			var root = Root();
			Initialize(root);
			var source = AssetPackageSource.Local(root);
			var first = AssetLoader.AddPackageAsync("dlc_sound", source).AsTask();
			var second = AssetLoader.AddPackageAsync("dlc_sound", source).AsTask();
			yield return Finish(first);
			yield return Finish(second);
			Assert.That(new[] { first, second }.Count(t => t.IsCompletedSuccessfully), Is.EqualTo(1));
			Assert.That(new[] { first, second }.Single(t => t.IsFaulted).Exception.InnerException, Is.InstanceOf<InvalidOperationException>());

			// 足せた方の置き場が残っていれば、同梱のファイルから読める
			var scope = new AssetScope();
			AudioClip clip = null;
			yield return Wait(AssetLoader.LoadAsync<AudioClip>("tone_440_1s", scope), value => clip = value);
			Assert.That(clip, Is.Not.Null);
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator AddPackageIsCancelledWhenReinitializedWhileWaiting()
		{
			var root = Root();
			Initialize(root);
			var adding = AssetLoader.AddPackageAsync("dlc_sound", AssetPackageSource.Local(root)).AsTask();
			Assert.That(adding.IsCompleted, Is.False, "The add finished without waiting, so this does not test the reinitialization");

			// 目録を読んでいる間に起動し直す
			AssetLoader.Shutdown();
			Initialize(root);
			yield return Finish(adding);
			Assert.That(adding.IsCanceled || adding.Exception?.InnerException is OperationCanceledException, Is.True,
				"The add succeeded on the runtime that was shut down");
			Assert.That(AssetLoader.Packages, Is.EquivalentTo(new[] { "base" }));
		}

		[UnityTest]
		public IEnumerator CancellingOneLoadDoesNotCancelAnother()
		{
			var root = Root();
			Initialize(root);
			var keys = ReadCatalog(root, "base").Entries.Where(e => e.Type == "Texture2D").Select(e => e.Key).Distinct().Take(3).ToArray();
			Assert.That(keys.Length, Is.EqualTo(3));
			var scope = new AssetScope();
			using (var first = new CancellationTokenSource())
			{
				var cancelled = AssetLoader.LoadAsync<Texture2D>(keys[0], scope, new AssetLoadOptions { Cancellation = first.Token }).AsTask();
				first.Cancel();
				yield return Finish(cancelled);
				Assert.That(cancelled.IsCanceled || cancelled.Exception?.InnerException is OperationCanceledException, Is.True);
			}

			// 取り消しの後に、取り消せる読み込みを 2 つ並べて、片方だけを取り消す
			using var second = new CancellationTokenSource();
			using var third = new CancellationTokenSource();
			var b = AssetLoader.LoadAsync<Texture2D>(keys[1], scope, new AssetLoadOptions { Cancellation = second.Token }).AsTask();
			var c = AssetLoader.LoadAsync<Texture2D>(keys[2], scope, new AssetLoadOptions { Cancellation = third.Token }).AsTask();
			second.Cancel();
			yield return Finish(b);
			yield return Finish(c);
			Assert.That(b.IsCanceled || b.Exception?.InnerException is OperationCanceledException, Is.True, "The cancelled load was not cancelled");
			Assert.That(c.IsCompletedSuccessfully, Is.True, "Another load was cancelled");

			// 終わった読み込みのトークンを後から取り消しても、フレームの処理が止まらない
			third.Cancel();
			yield return null;
			var later = AssetLoader.LoadAsync<Texture2D>(keys[0], scope).AsTask();
			yield return Finish(later);
			Assert.That(later.IsCompletedSuccessfully, Is.True, "Loads stopped after the late cancellation");
			scope.Dispose();
		}

		[UnityTest]
		public IEnumerator DependenciesStayOpenWhileTheMainReadRuns()
		{
			var root = Root();
			Initialize(root, 0);
			var catalog = ReadCatalog(root, "base");
			var entry = catalog.Entries.First(e => e.Type == "GameObject" && catalog.Bundles[e.Bundle].DependencySet >= 0 && !catalog.Bundles[e.Bundle].Scene);
			var bundles = 1 + catalog.DependencySets[catalog.Bundles[entry.Bundle].DependencySet].Bundles.Length;
			var scope = new AssetScope();
			var load = AssetLoader.LoadAsync<GameObject>(entry.Key, scope).AsTask();

			// 全部のバンドルが開いたフレームで、読む処理が始まる
			yield return WaitUntil(() => AssetLoader.OpenBundleCount >= bundles || load.IsCompleted, 10, "Bundles did not open");
			Assert.That(load.IsCompleted, Is.False, "The load finished in the same frame, so the read cannot be checked");
			scope.Dispose();
			AssetLoader.UnloadUnused();
			Assert.That(AssetLoader.OpenBundleCount, Is.EqualTo(bundles), "A dependency was closed while the main bundle was still being read");
			yield return Finish(load);
			yield return WaitUntil(() => AssetLoader.OpenBundleCount == 0, 10, "Bundles were not closed after the read");
		}

		[UnityTest]
		public IEnumerator DecryptedRawFileSurvivesAnUpdate()
		{
			var v1 = Root();
			var v2 = Path.Combine(Path.GetDirectoryName(v1), "development-v2");
			using var server = new LocalFileServer(v1);
			yield return InitializeRemote(server, CacheRoot("plain-update"), new AssetchelTuning());
			var first = new AssetScope("first");
			string path = null;
			yield return Wait(AssetLoader.GetRawPathAsync("sphere", first), value => path = value);

			server.Root = v2;
			yield return Wait(AssetLoader.CheckUpdateAsync(), _ => { });
			AssetLoader.ApplyUpdate();
			var second = new AssetScope("second");
			string again = null;
			yield return Wait(AssetLoader.GetRawPathAsync("sphere", second), value => again = value);
			Assert.That(again, Is.EqualTo(path));

			first.Dispose();
			Assert.That(File.Exists(path), Is.True, "The decrypted file was deleted while another owner still used it");
			second.Dispose();
			Assert.That(File.Exists(path), Is.False, "The decrypted file was not deleted after every owner released it");
		}

		[UnityTest]
		public IEnumerator StaleLocalCatalogIsFetchedAgainWhenItsDependenciesChanged()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var cache = CacheRoot("stale-dlc");
			// 本体だけが更新され、前の版の dlc_fx の目録が手元に残っている形を作る（使う本体のバンドルのハッシュだけが違う）
			var hash = File.ReadAllText(Path.Combine(root, "dlc_fx.version")).Trim();
			var json = File.ReadAllText(Path.Combine(root, "dlc_fx_" + hash + ".json"));
			var used = JsonUtility.FromJson<CatalogView>(json).DependsOn.First(d => d.Package == "base").Bundles[0].Hash;
			File.WriteAllText(Path.Combine(cache, "dlc_fx_stale.json"), json.Replace(used, new string('0', used.Length)));
			File.WriteAllText(Path.Combine(cache, "dlc_fx.version"), "stale");
			// 手で置いた目録には版の記録が無く、ビルドしたアプリでは捨てられるので、版を比べない
			AssetLoader.AppVersionOverride = () => null;

			yield return InitializeRemote(server, cache, new AssetchelTuning());
			var adding = AssetLoader.AddPackageAsync("dlc_fx").AsTask();
			yield return Finish(adding);
			Assert.That(adding.IsCompletedSuccessfully, Is.True, "The stale local catalog was not replaced: " + adding.Exception?.InnerException?.Message);
			Assert.That(File.ReadAllText(Path.Combine(cache, "dlc_fx.version")).Trim(), Is.EqualTo(hash));
		}

		[UnityTest]
		public IEnumerator MissingCryptoDoesNotDeleteTheDownloadedBundle()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var cache = CacheRoot("no-crypto");
			var task = AssetLoader.InitializeAsync(new AssetchelSetup { CacheRoot = cache, RemoteBaseUrl = server.BaseUrl }).AsTask();
			yield return Finish(task);
			Assert.That(task.IsCompletedSuccessfully, Is.True);
			var catalog = ReadCatalog(root, "base");
			var entry = catalog.Entries.First(e => e.Type == "Texture2D" && catalog.Bundles[e.Bundle].Encrypted && catalog.Bundles[e.Bundle].DependencySet < 0);

			var load = AssetLoader.LoadAsync<Texture2D>(entry.Key, new AssetScope()).AsTask();
			yield return Finish(load);
			Assert.That(load.IsFaulted, Is.True);
			StringAssert.Contains("No crypto", load.Exception.InnerException.Message);
			Assert.That(AssetLoader.BundlesDownloaded, Is.EqualTo(1), "The bundle was deleted and downloaded again although only the setup was wrong");
			Assert.That(Directory.GetFiles(cache, catalog.Bundles[entry.Bundle].Name + "_*.bundle"), Is.Not.Empty, "The downloaded bundle was deleted");
		}

		[UnityTest]
		public IEnumerator PredownloadRefusesToRunAfterItsPackageIsRemoved()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("predownload-removed"), new AssetchelTuning());
			var adding = AssetLoader.AddPackageAsync("dlc_sound").AsTask();
			yield return Finish(adding);
			Assert.That(adding.IsCompletedSuccessfully, Is.True);
			var context = AssetLoader.CreatePredownload(new[] { "dlc_sound" });
			Assert.That(context.TotalFiles, Is.GreaterThan(0));

			AssetLoader.RemovePackage("dlc_sound");
			Assert.Throws<InvalidOperationException>(() => context.RunAsync(), "A predownload ran with the states of a removed package");
		}

		[UnityTest]
		public IEnumerator CancelledPredownloadReleasesItsUnansweredRequest()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("predownload-question"), new AssetchelTuning
			{
				DownloadErrors = AssetErrorHandling.Retry,
				Retry = new AssetRetryOptions { MaxCount = 0, ExplicitCount = 2, InitialDelaySeconds = 0.01f, DelayMultiplier = 1, MaxDelaySeconds = 0.01f },
			});
			var context = AssetLoader.CreatePredownload(null, new[] { "cube" });
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503 };
			AssetchelRetryRequest pending = null;
			var run = context.RunAsync(default, null, request => pending = request).AsTask();
			yield return WaitUntil(() => pending != null, 20, "The predownload did not ask");

			// 答えずに一括ダウンロードをやめる。後の読み込みは、その問い合わせを待たずに取れる
			context.Cancel();
			yield return Finish(run);
			AssetLoader.DevelopmentFaults = null;
			var load = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
			yield return Finish(load);
			Assert.That(load.IsCompletedSuccessfully, Is.True, "The load waits for the request of the cancelled predownload");
		}

		[UnityTest]
		public IEnumerator BrokenCachedCatalogIsFetchedAgain()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var cache = CacheRoot("broken-catalog");
			yield return InitializeRemote(server, cache, new AssetchelTuning());
			AssetLoader.Shutdown();
			var hash = File.ReadAllText(Path.Combine(cache, "base.version")).Trim();
			File.WriteAllText(Path.Combine(cache, "base_" + hash + ".json"), "broken");

			yield return InitializeRemote(server, cache, new AssetchelTuning());
			Assert.That(AssetLoader.IsInitialized, Is.True);
		}

		[Test]
		public void VersionSwitchKeepsTheUnfinishedRecord()
		{
			var root = CacheRoot("switch-record");
			// 前の切り替えが書き終わらずに残した記録
			File.WriteAllText(Path.Combine(root, CatalogRegistry.SwitchFileName), "base=old\n");
			CatalogRegistry.WriteVersions(root, new[] { ("dlc", "new") });
			Assert.That(File.ReadAllText(Path.Combine(root, "base.version")).Trim(), Is.EqualTo("old"), "The unfinished version was lost");
			Assert.That(File.ReadAllText(Path.Combine(root, "dlc.version")).Trim(), Is.EqualTo("new"));
			Assert.That(File.Exists(Path.Combine(root, CatalogRegistry.SwitchFileName)), Is.False);
		}

		[UnityTest]
		public IEnumerator BundleOnlyLeavesDependenciesToTheGlobalDefault()
		{
			var root = Root();
			Initialize(root, 0);
			AssetLoader.Tuning.UnloadObjects = AssetUnloadObjects.Keep;
			var catalog = ReadCatalog(root, "base");
			var entry = catalog.Entries.First(e => e.Type == "GameObject" && catalog.Bundles[e.Bundle].DependencySet >= 0 && !catalog.Bundles[e.Bundle].Scene);
			var scope = new AssetScope();
			GameObject prefab = null;
			yield return Wait(AssetLoader.LoadAsync<GameObject>(entry.Key, scope,
				new AssetLoadOptions { UnloadObjects = AssetUnloadObjects.Destroy, UnloadScope = AssetUnloadScope.BundleOnly }), value => prefab = value);
			var material = prefab.GetComponentInChildren<MeshRenderer>().sharedMaterial;
			Assert.That(material, Is.Not.Null);

			scope.Dispose();
			AssetLoader.UnloadUnused();
			yield return null;
			Assert.That(material != null, Is.True, "The dependency did not follow the global default (Keep)");
			Assert.That(prefab == null, Is.True, "The main bundle did not follow the load's option (Destroy)");
		}

		[UnityTest]
		public IEnumerator WebModeRetriesThroughTheRetryHandler()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				RemoteBaseUrl = server.BaseUrl,
				WebMode = true,
				Crypto = new TestCrypto(),
				Tuning = new AssetchelTuning
				{
					DownloadErrors = AssetErrorHandling.Retry,
					Retry = new AssetRetryOptions { MaxCount = 1, ExplicitCount = 2, InitialDelaySeconds = 0.01f, DelayMultiplier = 1, MaxDelaySeconds = 0.01f },
				},
			}).AsTask();
			yield return Finish(task);
			Assert.That(task.IsCompletedSuccessfully, Is.True);
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			var asked = 0;
			AssetLoader.RetryHandler = request =>
			{
				asked++;
				AssetLoader.DevelopmentFaults = null;
				request.Retry();
			};
			try
			{
				// バンドルを URL から開くとき
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503 };
				var scope = new AssetScope();
				var load = AssetLoader.LoadAsync<Object>("cube", scope).AsTask();
				yield return Finish(load);
				Assert.That(load.IsCompletedSuccessfully, Is.True, "The web open was not retried");
				Assert.That(asked, Is.GreaterThanOrEqualTo(1));
				Assert.That(errors.Count(e => e.Kind == AssetchelErrorKind.Download && e.ResponseCode == 503), Is.GreaterThanOrEqualTo(2), "Implicit retries are not counted");

				// 生データ
				errors.Clear();
				asked = 0;
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503 };
				var raw = AssetLoader.LoadRawAsync("sphere", scope).AsTask();
				yield return Finish(raw);
				Assert.That(raw.IsCompletedSuccessfully, Is.True, "The raw download was not retried");
				Assert.That(asked, Is.GreaterThanOrEqualTo(1));
				Assert.That(errors.Count(e => e.Kind == AssetchelErrorKind.Download && e.ResponseCode == 503), Is.GreaterThanOrEqualTo(2));
				scope.Dispose();
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
				AssetLoader.RetryHandler = null;
			}
		}
	}
}