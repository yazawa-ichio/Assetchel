using System;
using System.Collections;
using System.IO;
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
	/// Resources から読むキーを通す。Player では、ビルドの前に作った一覧で読めることを確かめる。
	/// </summary>
	/// <remarks>
	/// 素材は <see cref="AssetchelFixtureSetup"/> が作る（Boot フォルダの Resources）。
	/// </remarks>
	[PrebuildSetup(typeof(AssetchelFixtureSetup))]
	public sealed class AssetchelResourcesTests
	{
		[SetUp]
		public void SetUp()
		{
			AssetchelTestHook.Use(false);
		}

		[TearDown]
		public void TearDown()
		{
			AssetLoader.Shutdown();
			AssetchelTestHook.Restore();
		}

		static IEnumerator Wait<T>(ValueTask<T> task, Action<T> onResult) => AssetchelCoreTests.Wait(task, onResult);

		static IEnumerator WaitFailure<T>(ValueTask<T> task, Action<Exception> onError) => WaitFailure(task.AsTask(), onError);

		static IEnumerator WaitFailure(ValueTask task, Action<Exception> onError) => WaitFailure(task.AsTask(), onError);

		static IEnumerator WaitDone(ValueTask task)
		{
			var awaited = task.AsTask();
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
		}

		static IEnumerator WaitFailure(Task awaited, Action<Exception> onError)
		{
			var limit = Time.realtimeSinceStartup + 30;
			while (!awaited.IsCompleted && Time.realtimeSinceStartup < limit)
			{
				yield return null;
			}
			Assert.That(awaited.IsCompleted, Is.True, "終わりません");
			Assert.That(awaited.IsFaulted || awaited.IsCanceled, Is.True, "失敗しませんでした");
			onError(awaited.IsCanceled ? new OperationCanceledException() : awaited.Exception.InnerException);
		}

		[UnityTest]
		public IEnumerator LoadsResourcesWithoutBundles()
		{
			AssetLoader.SetVariant("locale", "ja");
			AssetLoader.InitializeResources();
			Assert.That(AssetLoader.IsResourcesInitialized, Is.True);
			Assert.That(AssetLoader.IsInitialized, Is.False, "バンドルの側まで初期化されています");
			Assert.That(AssetLoader.IsResourceKey("boot_logo"), Is.True);
			Assert.That(AssetLoader.IsResourceKey("checker"), Is.False);

			using var scope = new AssetScope();
			yield return Wait(AssetLoader.LoadAsync<TextAsset>("boot_message", scope), text => Assert.That(text.text, Is.EqualTo("起動できませんでした")));
			yield return Wait(AssetLoader.LoadAsync<Texture2D>("boot_logo", scope), texture => Assert.That(texture, Is.Not.Null));
			yield return Wait(AssetLoader.LoadAsync(new AssetRef<GameObject>("BootDialog"), scope),
				prefab => Assert.That(prefab.transform.Find("Body"), Is.Not.Null));
			yield return Wait(AssetLoader.TryCacheLoadAsync<Texture2D>("boot_logo", scope), result => Assert.That(result.IsLoaded, Is.True));
			Assert.That(AssetLoader.IsDownloaded("boot_logo"), Is.True);

			AssetLoader.SetVariant("locale", "en");
			Assert.That(AssetLoader.LoadResource<TextAsset>("boot_message", scope).text, Is.EqualTo("Failed to start"));

			GameObject instance = null;
			yield return Wait(AssetLoader.InstantiateAsync("BootDialog", null), created => instance = created);
			Assert.That(instance.name, Does.StartWith("BootDialog"));
			Object.Destroy(instance);

			// バンドルのキーは、バンドルの側を初期化するまで無いものとする
			yield return WaitFailure(AssetLoader.LoadAsync<Texture2D>("checker", scope),
				error => Assert.That(error, Is.InstanceOf<AssetKeyNotFoundException>()));
			Assert.Throws<AssetKeyNotFoundException>(() => AssetLoader.LoadResource<Texture2D>("checker", scope));
		}

		[UnityTest]
		public IEnumerator ResourcesOutliveFailedInitializationAndShutdown()
		{
			AssetLoader.SetVariant("locale", "en");
			var failed = AssetLoader.InitializeAsync(new AssetchelSetup { BuiltinRoot = TestPaths.Project("AssetchelNoSuchFolder") });
			yield return WaitFailure(failed, error => Assert.That(error, Is.InstanceOf<FileNotFoundException>()));
			Assert.That(AssetLoader.IsInitialized, Is.False);
			Assert.That(AssetLoader.IsResourcesInitialized, Is.True, "初期化に失敗したら Resources も使えなくなりました");

			// 起動に失敗したときのダイアログを想定する
			using var scope = new AssetScope();
			yield return Wait(AssetLoader.LoadAsync<TextAsset>("boot_message", scope), text => Assert.That(text.text, Is.EqualTo("Failed to start")));

			AssetchelCoreTests.Initialize(AssetchelCoreTests.Root());
			Assert.That(AssetLoader.LoadResource<TextAsset>("boot_message", scope).text, Is.EqualTo("Failed to start"), "読み分けが核に渡っていません");
			yield return Wait(AssetLoader.LoadAsync<TextAsset>("greeting", scope), text => Assert.That(text.text, Is.EqualTo("Hello")));
			Assert.Throws<InvalidOperationException>(() => AssetLoader.LoadResource<TextAsset>("greeting", scope));

			// Resources のものは数えない
			yield return WaitDone(AssetLoader.PreloadAsync(new[] { "boot_logo", "checker" }, scope));
			Assert.That(AssetLoader.DescribeLeases(), Does.Not.Contain("boot_logo"));

			AssetLoader.Shutdown();
			Assert.That(AssetLoader.IsResourcesInitialized, Is.True, "終了で Resources も消えました");
			yield return Wait(AssetLoader.LoadAsync<TextAsset>("boot_message", scope), text => Assert.That(text.text, Is.EqualTo("Failed to start")));
		}

		[UnityTest]
		public IEnumerator CancellationAppliesAfterTheLoad()
		{
			AssetLoader.InitializeResources();
			using var scope = new AssetScope();
			using var cancellation = new CancellationTokenSource();
			cancellation.Cancel();
			yield return WaitFailure(AssetLoader.LoadAsync<Texture2D>("boot_logo", scope, new AssetLoadOptions { Cancellation = cancellation.Token }),
				error => Assert.That(error, Is.InstanceOf<OperationCanceledException>()));
		}

		[Test]
		public void LoadingResourcesNeedsInitialization()
		{
			using var scope = new AssetScope();
			Assert.Throws<InvalidOperationException>(() => AssetLoader.LoadResource<Texture2D>("boot_logo", scope));
			Assert.Throws<InvalidOperationException>(() => AssetLoader.IsResourceKey("boot_logo"));
		}
	}
}