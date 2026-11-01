using System.Collections;
using Assetchel.Testing;
using Assetchel;
using Assetchel.Graph;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using static Assetchel.Tests.AssetchelCoreTests;

namespace Assetchel.Tests
{
	/// <summary>
	/// 焼いたものでの AssetGraph と、Editor の Play モードでの読み元の切り替えを通す。
	/// </summary>
	[PrebuildSetup(typeof(AssetchelFixtureSetup))]
	public sealed class AssetchelGraphTests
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
		}

		[UnityTest]
		public IEnumerator GraphFollowsDependenciesAndBindsToOwner()
		{
			var root = Root();
			Initialize(root);
			AssetLoader.SetVariant("locale", "ja");
			var scope = new AssetScope("graph");
			var rootRef = new AssetRef<GraphSample>("graph_a");

			AssetHolder holder = null;
			yield return Wait(AssetGraph.LoadAsync(rootRef, scope), value => holder = value);
			var a = holder.Resolve(rootRef);
			var b = holder.Resolve(a.Next[0]);
			Assert.That(holder.Resolve(b.Next[0]), Is.SameAs(a), "循環が止まっていません");
			Assert.That(holder.Resolve<TextAsset>("greeting").text, Is.EqualTo("こんにちは"));
			Assert.That(AssetLoader.AssetsRead, Is.EqualTo(3), "二重に読んでいます");
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(3), "辿って読んだ分が持ち主に結ばれていません");
			Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => holder.Resolve<TextAsset>("cube"));

			scope.Dispose();
			Assert.That(AssetLoader.LeaseCount, Is.Zero);
		}

		[UnityTest]
		public IEnumerator GraphReleasesEverythingWhenAPartFails()
		{
			var root = Root();
			Initialize(root);
			AssetLoader.SetVariant("locale", "ja");
			// あいさつを読んだら、目録に無いキーを続けて読ませる
			using var registration = AssetGraph.Register<TextAsset>((text, loader) => loader.Add<TextAsset>("no_such_key"));
			var scope = new AssetScope("graph");
			var load = AssetGraph.LoadAsync(new AssetRef<GraphSample>("graph_a"), scope).AsTask();
			yield return WaitUntil(() => load.IsCompleted, 30, "Did not finish");
			Assert.That(load.IsFaulted, Is.True, "A missing key did not fail the graph");
			Assert.That(AssetLoader.LeaseCount, Is.Zero, "Assets loaded before the failure are still held");
			scope.Dispose();
		}

#if UNITY_EDITOR
		[UnityTest]
		public IEnumerator PlayModeReadsBuiltOnlyForEditorBuiltPackages()
		{
			var root = Root();
			const string key = "greeting";
			var setup = new AssetchelSetup
			{
				BuiltinRoot = root,
				Crypto = new TestCrypto(),
			};
			AssetchelTestHook.Use(true);
			AssetLoader.Initialize(setup);
			AssetLoader.SetVariant("locale", "ja");
			var scope = new AssetScope();
			TextAsset fromProject = null;
			yield return Wait(AssetLoader.LoadAsync<TextAsset>(key, scope), value => fromProject = value);
			Assert.That(fromProject.text, Is.EqualTo("こんにちは"));
			Assert.That(AssetLoader.BundlesOpened, Is.Zero, "AssetDatabase から読んでいません");
			AssetLoader.Shutdown();

			AssetchelTestHook.Use(true, "base");
			AssetLoader.Initialize(setup);
			AssetLoader.SetVariant("locale", "ja");
			TextAsset fromBuilt = null;
			yield return Wait(AssetLoader.LoadAsync<TextAsset>(key, scope), value => fromBuilt = value);
			Assert.That(fromBuilt.text, Is.EqualTo("こんにちは"));
			Assert.That(AssetLoader.BundlesOpened, Is.GreaterThan(0), "焼いたものから読んでいません");
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(1), "焼いたものから読むのに数えていません");
			// バンドルから読んだものも AssetDatabase.Contains は true を返すので、実体で比べる
			var projectAsset = UnityEditor.AssetDatabase.LoadAssetAtPath<TextAsset>(UnityEditor.AssetDatabase.GetAssetPath(fromProject));
			Assert.That(fromProject, Is.SameAs(projectAsset));
			Assert.That(fromBuilt, Is.Not.SameAs(projectAsset));
			scope.Dispose();
		}
#endif
	}
}