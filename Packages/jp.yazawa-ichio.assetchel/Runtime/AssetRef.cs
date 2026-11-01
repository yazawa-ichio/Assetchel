using System;
using UnityEngine;

namespace Assetchel
{
	/// <summary>
	/// インスペクタで指定し、必要になってから読むアセットの参照。中身は公開エントリのキー。
	/// 読むときは今の読み分け（<see cref="AssetLoader.SetVariant"/>）で選び直す。
	/// </summary>
	[Serializable]
	public struct AssetRef<T> : IEquatable<AssetRef<T>> where T : UnityEngine.Object
	{
		[SerializeField]
		string m_Key;

#if UNITY_EDITOR
		[SerializeField]
		string m_EditorGuid;
#endif

		public AssetRef(string key)
		{
			m_Key = key;
#if UNITY_EDITOR
			m_EditorGuid = null;
#endif
		}

#if UNITY_EDITOR
		public AssetRef(string key, string guid)
		{
			m_Key = key;
			m_EditorGuid = guid;
		}

		public string EditorGuid => m_EditorGuid;
#endif

		public string Key => m_Key;
		public bool IsValid => !string.IsNullOrEmpty(m_Key);

		public override string ToString()
		{
			return $"AssetRef<{typeof(T).Name}>({m_Key})";
		}

		/// <summary>キーだけで比べる（GUID は Editor にしか無いため）。キーが null と空文字は等しい。</summary>
		public bool Equals(AssetRef<T> other) => AssetKeys.Equal(m_Key, other.m_Key);

		public override bool Equals(object obj) => obj is AssetRef<T> other && Equals(other);
		public override int GetHashCode() => AssetKeys.HashCode(m_Key);

		public static bool operator ==(AssetRef<T> left, AssetRef<T> right) => left.Equals(right);
		public static bool operator !=(AssetRef<T> left, AssetRef<T> right) => !left.Equals(right);
	}

	/// <summary>シーンの参照。中身はシーンのキー。</summary>
	[Serializable]
	public struct SceneRef : IEquatable<SceneRef>
	{
		[SerializeField]
		string m_Key;

#if UNITY_EDITOR
		[SerializeField]
		string m_EditorGuid;
#endif

		public SceneRef(string key)
		{
			m_Key = key;
#if UNITY_EDITOR
			m_EditorGuid = null;
#endif
		}

#if UNITY_EDITOR
		public SceneRef(string key, string guid)
		{
			m_Key = key;
			m_EditorGuid = guid;
		}

		public string EditorGuid => m_EditorGuid;
#endif

		public string Key => m_Key;
		public bool IsValid => !string.IsNullOrEmpty(m_Key);

		public override string ToString()
		{
			return $"SceneRef({m_Key})";
		}

		/// <summary>キーだけで比べる（GUID は Editor にしか無いため）。キーが null と空文字は等しい。</summary>
		public bool Equals(SceneRef other) => AssetKeys.Equal(m_Key, other.m_Key);

		public override bool Equals(object obj) => obj is SceneRef other && Equals(other);
		public override int GetHashCode() => AssetKeys.HashCode(m_Key);

		public static bool operator ==(SceneRef left, SceneRef right) => left.Equals(right);
		public static bool operator !=(SceneRef left, SceneRef right) => !left.Equals(right);
	}

	static class AssetKeys
	{
		public static bool Equal(string a, string b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);
		public static int HashCode(string key) => StringComparer.Ordinal.GetHashCode(key ?? string.Empty);
	}
}