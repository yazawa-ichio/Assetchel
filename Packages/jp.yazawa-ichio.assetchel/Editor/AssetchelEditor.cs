using System;
using System.Collections.Generic;
using UnityEditor;
using Object = UnityEngine.Object;

namespace Assetchel.Editor
{
	/// <summary>
	/// Editor の道具から同期で読む口。Play モード中には使えない。
	/// 焼いたものから読んだものは、スクリプトの再読み込みや Play モードに入るときにバンドルと一緒に破棄される。
	/// </summary>
	public static class AssetchelEditor
	{
		static readonly Dictionary<string, string> s_Variants = new Dictionary<string, string>(StringComparer.Ordinal);
		static AssetchelRuntime s_Runtime;
		static AssetchelEditorIndex s_Index;
		static Exception s_IndexError;

		/// <summary>
		/// プロジェクトに無いアセットを読む置き場を渡す。取得はしないので、手元の目録が要る（<see cref="AssetchelSetup.BuiltinRoot"/> か
		/// <see cref="AssetchelSetup.CacheRoot"/>）。
		/// </summary>
		public static void Initialize(AssetchelSetup setup)
		{
			Shutdown();
			s_Runtime = AssetLoader.CreateLocal(setup);
			foreach (var pair in s_Variants)
			{
				s_Runtime.SetVariant(pair.Key, pair.Value);
			}
			Invalidate();
		}

		/// <summary>手元の目録が要る。<see cref="Initialize"/> の後に呼ぶ。</summary>
		public static void AddPackage(string name, AssetPackageSource source = null)
		{
			if (s_Runtime == null)
			{
				throw new InvalidOperationException("Call AssetchelEditor.Initialize first.");
			}
			AssetLoader.AddLocalPackage(s_Runtime, name, source);
			Invalidate();
		}

		/// <summary>置き場を外し、開いたバンドルを閉じる。</summary>
		public static void Shutdown()
		{
			if (s_Runtime == null)
			{
				return;
			}
			s_Runtime.Shutdown();
			s_Runtime = null;
			Invalidate();
		}

		public static T Load<T>(string key) where T : Object
		{
			RequireEditMode();
			if (key == null)
			{
				throw new ArgumentNullException(nameof(key));
			}
			return (T)Load(key, typeof(T));
		}

		/// <summary>キーが見つからなければ、Editor が持つ GUID からキーを引き直す（改名や移動の後）。</summary>
		public static T Load<T>(AssetRef<T> reference) where T : Object
		{
			RequireEditMode();
			var key = reference.Key;
			if (!Index.HasKey(key) && Index.TryGetKey(reference.EditorGuid, out var current))
			{
				key = current;
			}
			if (string.IsNullOrEmpty(key))
			{
				throw new AssetKeyNotFoundException(reference.ToString());
			}
			return (T)Load(key, typeof(T));
		}

		static Object Load(string key, Type type)
		{
			// Resources から読むものは焼いたものに無いので、パッケージの指定にかかわらずプロジェクトから読む
			if (Index.TryGetProject(key, s_Variants, out var asset) && (asset.ResourcePath != null || !UsesBuilt(asset.Rule.Data.Package)))
			{
				return AssetDatabase.LoadAssetAtPath(asset.Path, type)
					?? throw new InvalidOperationException($"Type mismatch ({type.Name}): {asset.Path}");
			}
			if (s_Runtime != null && s_Runtime.TryGetEntry(key, out var entry))
			{
				return s_Runtime.LoadBuiltSynchronously(entry, type);
			}
			throw new AssetKeyNotFoundException(key);
		}

		static bool UsesBuilt(string package)
		{
			return s_Runtime != null && s_Runtime.ReadsBuiltInEditor(package);
		}

		/// <summary>以後の読み込みに効く。<paramref name="value"/> が null なら外す。</summary>
		public static void SetVariant(string name, string value)
		{
			if (value == null)
			{
				s_Variants.Remove(name);
			}
			else
			{
				s_Variants[name] = value;
			}
			s_Runtime?.SetVariant(name, value);
		}

		/// <summary>開いている焼いたバンドルを閉じ、規則を読み直す。置き場はそのまま。</summary>
		public static void UnloadAll()
		{
			if (s_Runtime != null)
			{
				EditorBundleCache.Release(s_Runtime);
			}
			Invalidate();
		}

		/// <summary><see cref="AssetLoader"/> が Play モード外で開いたものも含む。</summary>
		public static int OpenBundleCount => EditorBundleCache.Count;

		/// <summary>
		/// ビルドが前回の出力を動かせるよう、フォルダーの下のバンドルを閉じる。<see cref="AssetLoader"/> が開いたものも閉じる。
		/// 置き場と目録はそのままなので、次に読むときは開き直す。
		/// </summary>
		internal static int CloseBundlesUnder(string folder) => EditorBundleCache.CloseUnder(folder);

		internal static AssetchelEditorIndex Index
		{
			get
			{
				if (s_Index != null)
				{
					return s_Index;
				}
				// インスペクタは描画のたびに引くので、作れなかったこともプロジェクトが変わるまで覚えておく
				if (s_IndexError != null)
				{
					throw new InvalidOperationException(s_IndexError.Message, s_IndexError);
				}
				try
				{
					s_Index = AssetchelEditorIndex.Create(AssetchelSettings.Find(), s_Runtime?.Registry);
				}
				catch (Exception error)
				{
					s_IndexError = error;
					throw;
				}
				return s_Index;
			}
		}

		internal static void Invalidate()
		{
			s_Index = null;
			s_IndexError = null;
			AssetchelResourcesList.Invalidate();
		}

		static void RequireEditMode()
		{
			if (EditorApplication.isPlayingOrWillChangePlaymode)
			{
				throw new InvalidOperationException("AssetchelEditor.Load cannot be used in Play mode. Use AssetLoader.LoadAsync.");
			}
		}

		[InitializeOnLoadMethod]
		static void Register()
		{
			EditorApplication.playModeStateChanged += change =>
			{
				// Play モードに入るときにバンドルは全部閉じられるので、置き場も外しておく
				if (change == PlayModeStateChange.ExitingEditMode)
				{
					Shutdown();
				}
			};
		}
	}

	internal sealed class AssetchelEditorWatcher : AssetPostprocessor
	{
		static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
		{
			AssetchelEditor.Invalidate();
		}
	}
}