using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Assetchel.Testing;
using Assetchel;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.TestTools;
using UnityEngine.TestTools.Constraints;
using AllocationIs = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;
using static Assetchel.Tests.AssetchelCoreTests;

namespace Assetchel.Tests
{
	/// <summary>
	/// CRC の照合、読み込んだものの参照の保持、非同期の終了と初期化の待ち、アロケーションを通す。
	/// </summary>
	[PrebuildSetup(typeof(AssetchelFixtureSetup))]
	public sealed class AssetchelRuntimeTests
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

		static IEnumerator InitializeRemote(LocalFileServer server, string cache, bool verifyCrc)
		{
			var task = AssetLoader.InitializeAsync(new AssetchelSetup
			{
				CacheRoot = cache,
				RemoteBaseUrl = server.BaseUrl,
				Crypto = new TestCrypto(),
				Tuning = new AssetchelTuning { VerifyCrc = verifyCrc, UnloadDelaySeconds = 0.1f },
			}).AsTask();
			yield return WaitUntil(() => task.IsCompleted, 20, "Initialization did not finish");
			if (task.IsFaulted)
			{
				throw task.Exception.InnerException;
			}
		}

		static IEnumerator Wait(ValueTask task)
		{
			var awaited = task.AsTask();
			yield return WaitUntil(() => awaited.IsCompleted, 30, "Did not finish");
			if (awaited.IsFaulted)
			{
				throw awaited.Exception.InnerException;
			}
		}

		/// <summary>ファイルの後ろの方を 1 バイト壊す。先頭の目次は無事なので、照合しなければ開けてしまう。</summary>
		static void Corrupt(string path)
		{
			var bytes = File.ReadAllBytes(path);
			bytes[bytes.Length * 3 / 4] ^= 0xFF;
			File.WriteAllBytes(path, bytes);
		}

		static FileState FileStateOf(string fileName)
		{
			return AssetLoader.CurrentRuntime.AllFiles().Single(file => file.FileName == fileName);
		}

		[UnityTest]
		public IEnumerator VerifiesCrcOnceAndRedownloadsCorruptedFile()
		{
			var root = Root();
			var cache = CacheRoot("crc");
			var bundle = ReadCatalog(root, "base").Bundles.First(b => b.Name.Contains("models"));
			var source = Directory.GetFiles(root).First(f => Path.GetFileName(f).StartsWith(bundle.Name + "_", StringComparison.Ordinal));
			var cached = Path.Combine(cache, Path.GetFileName(source));

			// 手元に壊れたファイルを置いておく。照合で弾いて取り直すはず
			File.Copy(source, cached);
			Corrupt(cached);
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, cache, true);
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				var scope = new AssetScope();
				Object cube = null;
				LogAssert.ignoreFailingMessages = true;
				yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Object>("cube", scope), value => cube = value);
				LogAssert.ignoreFailingMessages = false;
				Assert.That(cube, Is.Not.Null, "Corrupted file was not redownloaded");
				Assert.That(errors.Any(e => e.Kind == AssetchelErrorKind.OpenBundle && e.WillRetry), Is.True, "CRC mismatch was not reported");
				Assert.That(File.ReadAllBytes(cached), Is.EqualTo(File.ReadAllBytes(source)));
				Assert.That(FileStateOf(Path.GetFileName(source)).VerifiedAt, Is.GreaterThanOrEqualTo(0d), "Verified file was not remembered");
				scope.Dispose();
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
			AssetLoader.UnloadUnused();
			AssetLoader.Shutdown();

			// 照合に通ったことは実行中だけ覚える。次の起動では、取り直さずにもう一度照合する
			yield return InitializeRemote(server, cache, true);
			Assert.That(FileStateOf(Path.GetFileName(source)).VerifiedAt, Is.LessThan(0d), "Verified state was carried over to the next run");
			Object again = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Object>("cube", new AssetScope()), value => again = value);
			Assert.That(again, Is.Not.Null);
			Assert.That(AssetLoader.BundlesDownloaded, Is.Zero);
			Assert.That(FileStateOf(Path.GetFileName(source)).VerifiedAt, Is.GreaterThanOrEqualTo(0d));
		}

		[UnityTest]
		public IEnumerator VerificationExpiresAfterLifetime()
		{
			var root = Root();
			var cache = CacheRoot("crc-lifetime");
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, cache, true);
			var tuning = AssetLoader.Tuning.Clone();
			tuning.VerificationLifetimeSeconds = -1;
			AssetLoader.Tuning = tuning;
			var bundle = ReadCatalog(root, "base").Bundles.First(b => b.Name.Contains("models"));
			var fileName = Path.GetFileName(Directory.GetFiles(root).First(f => Path.GetFileName(f).StartsWith(bundle.Name + "_", StringComparison.Ordinal)));

			IEnumerator LoadAndClose()
			{
				var scope = new AssetScope();
				yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Object>("cube", scope), _ => { });
				scope.Dispose();
				AssetLoader.UnloadUnused();
				yield return WaitUntil(() => AssetLoader.OpenBundleCount == 0, 10, "Bundles were not closed");
			}

			yield return LoadAndClose();
			var first = FileStateOf(fileName).VerifiedAt;
			Assert.That(first, Is.GreaterThanOrEqualTo(0d));

			// 無期限なら、開き直しても照合しない
			yield return LoadAndClose();
			Assert.That(FileStateOf(fileName).VerifiedAt, Is.EqualTo(first), "Verified again within the lifetime");

			// 有効時間を過ぎていれば（既定の 0 は常に過ぎている）、開き直すときにもう一度照合する
			tuning = AssetLoader.Tuning.Clone();
			tuning.VerificationLifetimeSeconds = 0;
			AssetLoader.Tuning = tuning;
			yield return LoadAndClose();
			Assert.That(FileStateOf(fileName).VerifiedAt, Is.GreaterThan(first), "Not verified again after the lifetime");
		}

		[UnityTest]
		public IEnumerator VerifiesRawMd5AndRedownloadsCorruptedFile()
		{
			var root = Root();
			var cache = CacheRoot("md5");
			var source = Directory.GetFiles(root, "sphere_*").Single();
			var name = Path.GetFileName(source);
			using (var md5 = System.Security.Cryptography.MD5.Create())
			using (var stream = File.OpenRead(source))
			{
				var hash = string.Concat(md5.ComputeHash(stream).Select(b => b.ToString("x2")));
				Assert.That(name, Is.EqualTo("sphere_" + hash + ".obj"), "Raw file name does not carry its MD5");
			}

			// 手元に壊れたファイルを置いておく。MD5 の照合で弾いて取り直すはず
			var cached = Path.Combine(cache, name);
			File.Copy(source, cached);
			Corrupt(cached);
			using var server = new LocalFileServer(root);
			yield return InitializeRemote(server, cache, true);
			var errors = new List<AssetchelError>();
			AssetLoader.Error += errors.Add;
			try
			{
				byte[] bytes = null;
				yield return AssetchelCoreTests.Wait(AssetLoader.LoadRawAsync("sphere", new AssetScope()), value => bytes = value);
				var original = File.ReadAllBytes(TestPaths.Project(Path.Combine("RawContent", "sphere.obj")));
				Assert.That(bytes, Is.EqualTo(original), "Corrupted raw data was not redownloaded");
				Assert.That(errors.Any(e => e.Subject.Contains("sphere") && e.WillRetry), Is.True, "MD5 mismatch was not reported");
				Assert.That(FileStateOf(name).VerifiedAt, Is.GreaterThanOrEqualTo(0d), "Verified file was not remembered");
			}
			finally
			{
				AssetLoader.Error -= errors.Add;
			}
		}

		[UnityTest]
		public IEnumerator AnchorsLoadedAssetsWhileCached()
		{
			var root = Root();
			Initialize(root, 0.1f);
			var key = ReadCatalog(root, "base").Entries.First(e => e.Type == "Texture2D" && e.Variants.Length == 0).Key;
			var scope = new AssetScope();
			Texture2D texture = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Texture2D>(key, scope), value => texture = value);
			Assert.That(AssetLoader.AnchoredCount, Is.EqualTo(1), "Loaded asset is not anchored");

			var unloading = Resources.UnloadUnusedAssets();
			yield return WaitUntil(() => unloading.isDone, 10, "UnloadUnusedAssets did not finish");
			Assert.That(texture != null, Is.True, "Anchored asset was unloaded");

			scope.Dispose();
			AssetLoader.UnloadUnused();
			Assert.That(AssetLoader.AnchoredCount, Is.Zero, "Anchor survived closing the bundle");
		}

		[UnityTest]
		public IEnumerator ShutdownAsyncWaitsAndInitializeWaitsForUnload()
		{
			var root = Root();
			var key = ReadCatalog(root, "base").Entries.First(e => e.Type == "GameObject" && e.Variants.Length == 0).Key;
			Initialize(root);
			var scope = new AssetScope();
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<GameObject>(key, scope), _ => { });

			// 読み込み中のものを残したまま止める
			var other = ReadCatalog(root, "base").Entries.Last(e => e.Type == "GameObject" && e.Variants.Length == 0).Key;
			var loading = AssetLoader.LoadAsync<GameObject>(other, new AssetScope()).AsTask();
			yield return null;
			var stopping = AssetLoader.ShutdownAsync();
			yield return Wait(stopping);
			Assert.That(loading.IsCompleted, Is.True, "Pending load was left unfinished");
			Assert.That(AssetLoader.UnloadingCount, Is.GreaterThan(0), "Bundles were not unloaded in the background");

			// 閉じ終わるのを待ってから始めるので、同じバンドルを開き直せる
			yield return Wait(AssetLoader.InitializeAsync(new AssetchelSetup
			{
				BuiltinRoot = root,
				Crypto = new TestCrypto(),
			}));
			Assert.That(AssetLoader.UnloadingCount, Is.Zero);
			GameObject again = null;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<GameObject>(key, new AssetScope()), value => again = value);
			Assert.That(again, Is.Not.Null);
		}

		/// <summary>
		/// 暗号化したものを読むときの確保。読むときは確保しないこと、開くたびの確保が小さいことを、Unity の記録
		/// （テストの制約の AllocatingGCMemory、ProfilerRecorder の GC Allocated In Frame、Recorder の GC.Alloc）で確かめる。
		/// </summary>
		[UnityTest]
		public IEnumerator EncryptedStreamAllocatesLittle()
		{
			var key = System.Text.Encoding.ASCII.GetBytes("AssetchelTrialKey0123456789abcde");
			var plain = new byte[256 * 1024];
			new System.Random(1).NextBytes(plain);
			byte[] encrypted;
			using (var output = new MemoryStream())
			{
				AesCtrStream.Encrypt(new MemoryStream(plain, false), output, key);
				encrypted = output.ToArray();
			}
			var crypto = new AesCtrCrypto(key);
			var buffer = new byte[32 * 1024];
			// 暗号化の器と配列のプールを作っておく
			using (var warm = crypto.OpenRead(new MemoryStream(encrypted, false)))
			{
				warm.Read(buffer, 0, buffer.Length);
			}

			Assert.That(() => { _ = new byte[64]; }, AllocationIs.AllocatingGCMemory(), "Allocation detection is not available");
			using (var stream = crypto.OpenRead(new MemoryStream(encrypted, false)))
			{
				stream.Read(buffer, 0, buffer.Length);
				Assert.That(() =>
				{
					stream.Position = 100000;
					stream.Read(buffer, 0, buffer.Length);
				}, AllocationIs.Not.AllocatingGCMemory(), "Reading allocated");
			}

			// 開くたびの確保は、1 フレームの中で決まった回数だけ開いて、そのフレームの記録を割る
			const int Opens = 100;
			var inners = new MemoryStream[Opens];
			for (var i = 0; i < Opens; i++)
			{
				inners[i] = new MemoryStream(encrypted, false);
			}
			using var allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
			var allocations = Recorder.Get("GC.Alloc");
			allocations.FilterToCurrentThread();
			allocations.enabled = true;
			yield return null;
			for (var i = 0; i < Opens; i++)
			{
				using var stream = crypto.OpenRead(inners[i]);
				stream.Read(buffer, 0, buffer.Length);
			}
			yield return null;
			var bytesPerOpen = allocated.LastValue / (double)Opens;
			var allocationsPerOpen = allocations.sampleBlockCount / (double)Opens;
			allocations.enabled = false;
			Debug.Log($"AesCtrStream per open: {bytesPerOpen:F0} bytes, {allocationsPerOpen:F1} allocations");
			Assert.That(allocated.Valid, Is.True, "GC Allocated In Frame is not available");
			Assert.That(bytesPerOpen, Is.LessThan(1024), "Opening allocated too much (the key or the buffers are not reused?)");
		}

#if UNITY_EDITOR
		/// <summary>外から破棄された暗号化バンドルを開き直しても、前のファイルを掴んだまま残さない。</summary>
		[Test]
		public void EditorReopenClosesTheStaleStream()
		{
			var root = Root();
			var name = ReadCatalog(root, "base").Bundles.First(b => b.Encrypted).Name;
			var path = Directory.GetFiles(root, name + "_*.bundle").Single();
			var user = new object();
			var crypto = new TestCrypto();
			EditorBundleCache.Open(path, crypto, user).Unload(true);
			EditorBundleCache.Open(path, crypto, user);
			EditorBundleCache.Release(user);
			Assert.That(() =>
			{
				using var exclusive = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
			}, Throws.Nothing, "The stream of the destroyed bundle still holds the file");
		}
#endif

		/// <summary>8 の倍数でない位置・長さ・書き先で読んでも、元のとおりに復号できる。</summary>
		[Test]
		public void DecryptsAtUnalignedOffsets()
		{
			var key = System.Text.Encoding.ASCII.GetBytes("AssetchelTestKey0123456789abcdef");
			var plain = new byte[10000];
			new System.Random(2).NextBytes(plain);
			byte[] encrypted;
			using (var output = new MemoryStream())
			{
				AesCtrStream.Encrypt(new MemoryStream(plain, false), output, key);
				encrypted = output.ToArray();
			}
			using var stream = new AesCtrStream(new MemoryStream(encrypted, false), key);
			const int Start = 5;
			const int BufferOffset = 3;
			var buffer = new byte[plain.Length + BufferOffset];
			stream.Position = Start;
			var read = 0;
			while (read < plain.Length - Start)
			{
				var count = stream.Read(buffer, BufferOffset + read, Math.Min(13, plain.Length - Start - read));
				Assert.That(count, Is.GreaterThan(0));
				read += count;
			}
			Assert.That(buffer.Skip(BufferOffset).Take(plain.Length - Start), Is.EqualTo(plain.Skip(Start)));
		}

		[UnityTest]
		public IEnumerator DoesNotAllocateOnIdleTickOrCachedLoad()
		{
			var root = Root();
			Initialize(root, 30f);
			var key = ReadCatalog(root, "base").Entries.First(e => e.Type == "Texture2D" && e.Variants.Length == 0).Key;
			yield return AssetchelCoreTests.Wait(AssetLoader.LoadAsync<Texture2D>(key, new AssetScope()), _ => { });
			var runtime = AssetLoader.CurrentRuntime;

			// 保持と持ち主の記録をプールに溜めておく。バンドルは閉じ待ちのまま開いていて、読み込み済みの表に残る
			for (var i = 0; i < 3; i++)
			{
				var warm = new AssetScope();
				_ = AssetLoader.LoadAsync<Texture2D>(key, warm).Result;
				warm.Dispose();
				runtime.Tick();
			}
			var owner = new AssetScope("measured");

			Assert.That(() => { _ = new byte[64]; }, AllocationIs.AllocatingGCMemory(), "Allocation detection is not available");
			Assert.That(() => runtime.Tick(), AllocationIs.Not.AllocatingGCMemory(), "Idle tick allocated");
			Assert.That(() => { _ = AssetLoader.LoadAsync<Texture2D>(key, owner).Result; }, AllocationIs.Not.AllocatingGCMemory(),
				"Cached load allocated");
			owner.Dispose();
		}

		[UnityTest]
		public IEnumerator MisusedResultDoesNotBreakAnotherLoad()
		{
			var root = Root();
			Initialize(root);
			var keys = ReadCatalog(root, "base").Entries
				.Where(e => e.Type == "Texture2D" && e.Variants.Length == 0)
				.Select(e => e.Key)
				.Take(2)
				.ToArray();
			Assume.That(keys.Length, Is.EqualTo(2), "Two textures are needed");
			var scope = new AssetScope();

			var first = AssetLoader.LoadAsync<Texture2D>(keys[0], scope);
			yield return AssetchelCoreTests.Wait(first, _ => { });

			// 受け取り済みの完了元はプールへ戻り、次の読み込みが借りる
			var second = AssetLoader.LoadAsync<Texture2D>(keys[1], scope);
			Assert.That(second.IsCompleted, Is.False, "The second load must be in flight");

			// 結果の読み直しと、終わる前の同期の受け取りは誤用。例外にするだけで、借りている読み込みには触れない
			Assert.Throws<InvalidOperationException>(() => _ = first.Result);
			Assert.Throws<InvalidOperationException>(() => second.GetAwaiter().GetResult());

			Texture2D texture = null;
			yield return AssetchelCoreTests.Wait(second, value => texture = value);
			Assert.That(texture, Is.Not.Null);
			Assert.That(AssetLoader.LeaseCount, Is.EqualTo(2));
			scope.Dispose();
		}
	}
}