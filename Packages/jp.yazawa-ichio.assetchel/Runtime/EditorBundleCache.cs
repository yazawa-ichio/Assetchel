#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Assetchel
{
	/// <summary>
	/// Editor の Play モード外で開いたバンドルを持つ。同じバンドルは 2 つ開けないので、使う側の間で共有する。
	/// </summary>
	internal static class EditorBundleCache
	{
		sealed class Opened
		{
			public AssetBundle Bundle;
			public Stream Stream;
			public readonly List<object> Users = new List<object>();
		}

		static readonly Dictionary<string, Opened> s_Opened = new Dictionary<string, Opened>(StringComparer.OrdinalIgnoreCase);

		/// <summary>Play モードに入る前に閉じないと、実行時が同じバンドルを開けない。</summary>
		[InitializeOnLoadMethod]
		static void Register()
		{
			AssemblyReloadEvents.beforeAssemblyReload += UnloadAll;
			EditorApplication.playModeStateChanged += change =>
			{
				if (change == PlayModeStateChange.ExitingEditMode)
				{
					UnloadAll();
				}
			};
		}

		public static int Count => s_Opened.Count;

		/// <summary>開いていればそれを返す。<paramref name="user"/> が手放すまで開いておく。</summary>
		public static AssetBundle Open(string path, IAssetchelCrypto crypto, object user)
		{
			if (!s_Opened.TryGetValue(path, out var opened))
			{
				opened = new Opened();
				s_Opened[path] = opened;
			}
			if (opened.Bundle == null)
			{
				// 外から破棄されていたら、前のストリームを閉じてから開き直す。閉じないとファイルを掴んだまま残る
				opened.Stream?.Dispose();
				opened.Stream = null;
				try
				{
					opened.Bundle = Load(path, crypto, out opened.Stream);
				}
				catch
				{
					if (opened.Users.Count == 0)
					{
						s_Opened.Remove(path);
					}
					throw;
				}
			}
			if (!opened.Users.Contains(user))
			{
				opened.Users.Add(user);
			}
			return opened.Bundle;
		}

		static AssetBundle Load(string path, IAssetchelCrypto crypto, out Stream stream)
		{
			stream = null;
			if (!File.Exists(path))
			{
				throw new FileNotFoundException("Bundle file not found: " + path, path);
			}
			AssetBundle bundle;
			if (crypto != null)
			{
				stream = AssetLoader.OpenDecrypting(File.OpenRead(path), crypto);
				bundle = AssetBundle.LoadFromStream(stream);
			}
			else
			{
				bundle = AssetBundle.LoadFromFile(path);
			}
			if (bundle == null)
			{
				stream?.Dispose();
				throw new InvalidOperationException("Cannot open the bundle: " + path);
			}
			return bundle;
		}

		/// <summary>誰も使わなくなったら閉じる。読んだものも破棄する。</summary>
		public static void Release(object user)
		{
			List<string> closing = null;
			foreach (var pair in s_Opened)
			{
				if (pair.Value.Users.Remove(user) && pair.Value.Users.Count == 0)
				{
					(closing ??= new List<string>()).Add(pair.Key);
				}
			}
			if (closing == null)
			{
				return;
			}
			foreach (var path in closing)
			{
				Close(s_Opened[path]);
				s_Opened.Remove(path);
			}
		}

		/// <summary>
		/// フォルダーの下のファイルを開いているものを、使う側に関係なく閉じる。読んだものも破棄する。
		/// 使う側は開いたことを数えていないので、次に要るときに開き直す。
		/// </summary>
		public static int CloseUnder(string folder)
		{
			var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
			List<string> closing = null;
			foreach (var path in s_Opened.Keys)
			{
				if (IsUnder(path, root))
				{
					(closing ??= new List<string>()).Add(path);
				}
			}
			if (closing == null)
			{
				return 0;
			}
			foreach (var path in closing)
			{
				Close(s_Opened[path]);
				s_Opened.Remove(path);
			}
			return closing.Count;
		}

		static bool IsUnder(string path, string root)
		{
			try
			{
				return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception exception) when (exception is ArgumentException || exception is NotSupportedException || exception is PathTooLongException)
			{
				return false;
			}
		}

		/// <summary>読んだものも破棄する。</summary>
		public static void UnloadAll()
		{
			foreach (var opened in s_Opened.Values)
			{
				Close(opened);
			}
			s_Opened.Clear();
		}

		static void Close(Opened opened)
		{
			if (opened.Bundle != null)
			{
				opened.Bundle.Unload(true);
			}
			opened.Stream?.Dispose();
		}
	}
}
#endif