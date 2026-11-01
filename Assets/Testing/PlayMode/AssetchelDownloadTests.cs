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
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using static Assetchel.Tests.AssetchelCoreTests;

namespace Assetchel.Tests
{
	/// <summary>
	/// 一括ダウンロード（<see cref="PredownloadContext"/>）の再開、暗黙と明示の再試行、未接続の扱いを通す。
	/// </summary>
	[PrebuildSetup(typeof(AssetchelFixtureSetup))]
	public sealed class AssetchelDownloadTests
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
			AssetLoader.RetryHandler = null;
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

		static IEnumerator InitializeRemote(LocalFileServer server, string cache, int implicitRetries, int explicitRounds)
		{
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				CacheRoot = cache,
				RemoteBaseUrl = server.BaseUrl,
				Crypto = new TestCrypto(),
				Tuning = new AssetchelTuning
				{
					DownloadErrors = AssetErrorHandling.Retry,
					Retry = new AssetRetryOptions
					{
						MaxCount = implicitRetries,
						ExplicitCount = explicitRounds,
						InitialDelaySeconds = 0.01f,
						DelayMultiplier = 1,
						MaxDelaySeconds = 0.01f,
					},
				},
			}).AsTask();
			yield return WaitUntil(() => task.IsCompleted, 20, "Initialization did not finish");
			if (task.IsFaulted)
			{
				throw task.Exception.InnerException;
			}
		}

		static IEnumerator Run(Task task)
		{
			yield return WaitUntil(() => task.IsCompleted, 60, "Did not finish");
		}

		[UnityTest]
		public IEnumerator PredownloadResumesWithoutResettingProgress()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("predownload"), 0, 1);
			var context = AssetLoader.CreatePredownload(new[] { "base" });
			var total = context.TotalBytes;
			var files = context.TotalFiles;
			Assert.That(total, Is.EqualTo(AssetLoader.GetDownloadSize("base")));
			Assert.That(context.State, Is.EqualTo(PredownloadState.NotStarted));

			// models のバンドルだけ取れないようにする
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503, UrlContains = "models" };
			var first = context.RunAsync().AsTask();
			yield return Run(first);
			Assert.That(first.IsFaulted, Is.True);
			Assert.That(context.State, Is.EqualTo(PredownloadState.Failed));
			Assert.That(context.Error, Is.Not.Null);
			Assert.That(context.DownloadedFiles, Is.EqualTo(files - 1), "Other files were not downloaded");
			Assert.That(context.TotalBytes, Is.EqualTo(total), "Total changed");
			var stopped = context.Progress;
			Assert.That(stopped, Is.GreaterThan(0f).And.LessThan(1f));

			// 呼び直すと、取れ終わったものは飛ばして続きから取る。合計は変わらない
			AssetLoader.DevelopmentFaults = null;
			server.ResetCounters();
			var second = context.RunAsync().AsTask();
			yield return Run(second);
			Assert.That(second.IsCompletedSuccessfully, Is.True);
			Assert.That(context.State, Is.EqualTo(PredownloadState.Completed));
			Assert.That(context.TotalBytes, Is.EqualTo(total));
			Assert.That(context.DownloadedBytes, Is.EqualTo(total));
			Assert.That(context.Progress, Is.EqualTo(1f));
			Assert.That(server.Requests, Is.EqualTo(1), "Downloaded files were fetched again");
			Assert.That(AssetLoader.GetDownloadSize("base"), Is.Zero);
		}

		[UnityTest]
		public IEnumerator PredownloadByKeysAndCancel()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("predownload-keys"), 0, 1);
			var context = AssetLoader.CreatePredownload(null, new[] { "cube", "sphere" });
			Assert.That(context.TotalFiles, Is.GreaterThanOrEqualTo(2), "Bundles and raw data for the keys are not collected");
			Assert.Throws<AssetKeyNotFoundException>(() => AssetLoader.CreatePredownload(null, new[] { "no_such_key" }));

			// 取り消してから呼び直しても続きから取れる
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DelaySeconds = 0.5f };
			var cancelled = context.RunAsync().AsTask();
			yield return null;
			context.Cancel();
			yield return Run(cancelled);
			Assert.That(cancelled.IsCanceled, Is.True);
			Assert.That(context.State, Is.EqualTo(PredownloadState.Cancelled));

			AssetLoader.DevelopmentFaults = null;
			var resumed = context.RunAsync().AsTask();
			yield return Run(resumed);
			Assert.That(context.State, Is.EqualTo(PredownloadState.Completed));
			Assert.That(AssetLoader.IsDownloaded("cube"), Is.True);
		}

		[UnityTest]
		public IEnumerator PredownloadCancelFromAnotherThreadDoesNotBlockOrHitTheNextRun()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("predownload-thread-cancel"), 0, 1);
			var context = AssetLoader.CreatePredownload(new[] { "base" });
			AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DelaySeconds = 0.5f };
			using var first = new CancellationTokenSource();
			var firstRun = context.RunAsync(new AssetLoadOptions { Cancellation = first.Token }).AsTask();
			yield return null;

			// 別のスレッドからの取り消しは、メインスレッドを待たずに戻る
			var cancelling = Task.Run(() => first.Cancel());
			var limit = DateTime.UtcNow.AddSeconds(2);
			while (!cancelling.IsCompleted && DateTime.UtcNow < limit)
			{
				Thread.Sleep(1);
			}
			Assert.That(cancelling.IsCompleted, Is.True, "Cancelling from another thread waits for the main thread");

			// 積まれた取り消しが動く前に止めて呼び直しても、新しい実行は取り消されない
			context.Cancel();
			Assert.That(firstRun.IsCanceled, Is.True);
			var secondRun = context.RunAsync().AsTask();
			yield return null;
			yield return null;
			Assert.That(context.State, Is.Not.EqualTo(PredownloadState.Cancelled), "The cancellation of the first run cancelled the second");
			AssetLoader.DevelopmentFaults = null;
			yield return Run(secondRun);
			Assert.That(context.State, Is.EqualTo(PredownloadState.Completed));
		}

		[UnityTest]
		public IEnumerator ImplicitTimesExplicitRetries()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("retry-rounds"), 2, 3);
			var calls = 0;
			AssetLoader.RetryHandler = request =>
			{
				calls++;
				request.Retry();
			};
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503, UrlContains = "models" };
				var load = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
				yield return Run(load);
				Assert.That(load.IsFaulted, Is.True);
				var models = errors.Where(e => e.Kind == AssetchelErrorKind.Download && e.Subject.Contains("models")).ToArray();
				// 暗黙 2 回なので 1 組 3 回。組は 3 つまでなので、計 9 回。フックに聞くのは組の切れ目の 2 回
				Assert.That(models.Length, Is.EqualTo(9));
				Assert.That(models.Select(e => e.Attempt), Is.EqualTo(Enumerable.Range(1, 9)));
				Assert.That(calls, Is.EqualTo(2));
				Assert.That(models.Last().WillRetry, Is.False);
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator BatchRetriesShareOnePrompt()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("retry-batch"), 0, 2);
			var context = AssetLoader.CreatePredownload(null, new[] { "cube", "sphere" });
			var failed = 0;
			void Count(AssetchelError error)
			{
				if (error.Kind == AssetchelErrorKind.Download)
				{
					failed++;
				}
			}
			AssetLoader.Error += Count;
			var calls = 0;
			AssetchelRetryRequest pending = null;
			try
			{
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503 };
				var run = context.RunAsync(default, null, request =>
				{
					calls++;
					pending = request;
				}).AsTask();

				// 問い合わせ中に、ほかのファイルも全部失敗して同じ問い合わせに加わる
				yield return WaitUntil(() => failed >= context.TotalFiles, 30, "Files did not fail");
				Assert.That(calls, Is.EqualTo(1), "Each file asked separately");
				Assert.That(pending.Errors.Count, Is.EqualTo(context.TotalFiles), "Later failures are not in the request");
				pending.Retry();
				yield return Run(run);
				Assert.That(calls, Is.EqualTo(1), "Asked again after the last round");
				Assert.That(failed, Is.EqualTo(context.TotalFiles * 2), "Not all files retried together");
				Assert.That(context.State, Is.EqualTo(PredownloadState.Failed));
			}
			finally
			{
				AssetLoader.Error -= Count;
			}
		}

		[UnityTest]
		public IEnumerator LoadRetriesShareOneRequest()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("retry-loads"), 0, 2);
			var failed = 0;
			void Count(AssetchelError error)
			{
				if (error.Kind == AssetchelErrorKind.Download)
				{
					failed++;
				}
			}
			AssetLoader.Error += Count;
			var calls = 0;
			AssetchelRetryRequest pending = null;
			var added = 0;
			AssetLoader.RetryHandler = request =>
			{
				calls++;
				pending = request;
				request.ErrorAdded += _ => added++;
			};
			try
			{
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { DownloadFailureRate = 1, ForcedStatus = 503 };
				var scope = new AssetScope();
				var cube = AssetLoader.LoadAsync<Object>("cube", scope).AsTask();
				var sphere = AssetLoader.LoadAsync<Object>("sphere", scope).AsTask();

				// 一括でない読み込みも、返事を待つ間の失敗は全体の問い合わせ 1 つに加わる
				yield return WaitUntil(() => failed >= 2, 30, "Files did not fail");
				yield return new WaitForSecondsRealtime(0.5f);
				Assert.That(calls, Is.EqualTo(1), "Each load asked separately");
				Assert.That(pending.Errors.Count, Is.EqualTo(failed), "Later failures are not in the request");
				Assert.That(added, Is.EqualTo(failed - 1));
				pending.Abort();
				yield return Run(cube);
				yield return Run(sphere);
				Assert.That(cube.IsFaulted && sphere.IsFaulted, Is.True);
				Assert.That(calls, Is.EqualTo(1), "Asked again after the abort");
				scope.Dispose();
			}
			finally
			{
				AssetLoader.Error -= Count;
			}
		}

		[UnityTest]
		public IEnumerator OfflineFailuresDoNotCount()
		{
			var root = Root();
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, CacheRoot("offline"), 0, 1);
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				// 暗黙の再試行は 0 回。未接続なら数えずに、つながるまで待つ
				AssetLoader.DevelopmentFaults = new AssetchelDevelopmentFaults { Offline = true, DownloadFailureRate = 1, ForcedStatus = 0 };
				var load = AssetLoader.LoadAsync<Object>("cube", new AssetScope()).AsTask();
				yield return WaitUntil(() => errors.Count > 0, 10, "No error reported");
				for (var i = 0; i < 10; i++)
				{
					yield return null;
				}
				Assert.That(load.IsCompleted, Is.False, "Gave up while offline");
				Assert.That(errors.All(e => e.Offline && e.WillRetry), Is.True);

				AssetLoader.DevelopmentFaults = null;
				yield return Run(load);
				Assert.That(load.IsCompletedSuccessfully, Is.True, "Did not retry after reconnecting");
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}
	}
}