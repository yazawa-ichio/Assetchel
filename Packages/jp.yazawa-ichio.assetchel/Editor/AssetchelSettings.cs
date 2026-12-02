using System;
using UnityEditor;
using UnityEngine;

namespace Assetchel.Editor
{
	public enum AssetchelCompression
	{
		LZ4,
		LZMA,
		Uncompressed,
	}

	public enum AssetchelGrouping
	{
		Folder,

		/// <summary>直下のフォルダごと。直下に置いたアセットは規則のフォルダの分にまとめる。</summary>
		Subfolder,

		Asset,
	}

	public enum AssetchelKeyMode
	{
		/// <summary>バンドルに入るだけで、キーでは読めない。</summary>
		None,

		/// <summary>拡張子を除いたファイル名。</summary>
		FileName,

		/// <summary>規則のフォルダからの相対パス。区切りは <c>/</c>、拡張子は除く。</summary>
		RelativePath,

		/// <summary><see cref="IAssetchelKeyRule"/> を実装した型に任せる。</summary>
		Custom,
	}

	/// <summary>規則が当たらない依存の詰め方。</summary>
	public enum AssetchelAutoBundle
	{
		Individual,

		/// <summary>依存が置かれているフォルダごと。</summary>
		Folder,

		Single,
	}

	public enum AssetchelVariantDetection
	{
		/// <summary>パスの途中のフォルダ名が値（例: <c>.../ja/...</c>）。</summary>
		FolderName,

		/// <summary>ファイル名の末尾が <c>@値</c>（例: <c>greeting@ja.txt</c>）。</summary>
		Suffix,
	}

	public enum AssetchelEncryption
	{
		/// <summary>全体設定に従う。</summary>
		Default,
		On,
		Off,
	}

	/// <summary>規則が当たったアセットをどこから読むか。</summary>
	public enum AssetchelStorage
	{
		/// <summary>バンドルに入れる。</summary>
		Bundle,

		/// <summary>
		/// Player の Resources から読む。対象は <c>Resources</c> フォルダーの中のアセットだけで、まとめ方・ビルドセット・パッケージ・暗号化は
		/// 既定のままにする。
		/// </summary>
		Resources,
	}

	[Serializable]
	public sealed class AssetchelPackRuleData
	{
		/// <summary>
		/// 正規表現（1 行に 1 つ、どれかに合えば対象、空なら全部）。規則のフォルダからの拡張子つきの相対パスに当てる。
		/// 大文字と小文字は区別する。
		/// </summary>
		public string[] Patterns = Array.Empty<string>();

		/// <summary><c>.png</c> の形。大文字と小文字は区別しない。</summary>
		public string[] IgnoreExtensions = Array.Empty<string>();

		public AssetchelStorage Storage = AssetchelStorage.Bundle;
		public AssetchelGrouping Grouping = AssetchelGrouping.Folder;
		public AssetchelKeyMode Key = AssetchelKeyMode.None;

		/// <summary><see cref="AssetchelKeyMode.Custom"/> のときの型のアセンブリ修飾名。</summary>
		public string CustomKeyRule;

		/// <summary>空なら全部のセット。</summary>
		public string[] BuildSets = Array.Empty<string>();

		public string Package = "base";
		public AssetchelEncryption Encryption = AssetchelEncryption.Default;
	}

	[Serializable]
	public sealed class AssetchelFolderRule
	{
		public DefaultAsset Folder;
		public AssetchelPackRuleData Rule = new AssetchelPackRuleData();
	}

	/// <summary>例: <c>locale</c> の <c>ja</c> / <c>en</c>。</summary>
	[Serializable]
	public sealed class AssetchelVariant
	{
		public string Name;
		public string[] Values = Array.Empty<string>();
		public AssetchelVariantDetection Detection = AssetchelVariantDetection.FolderName;
	}

	[Serializable]
	public sealed class AssetchelPackageDefinition
	{
		public string Name;
		public string[] DependsOn = Array.Empty<string>();

		/// <summary><see cref="IAssetchelCrypto"/> の実装のアセンブリ修飾名。空なら全体設定のもの。</summary>
		public string Crypto;

		/// <summary>Editor で AssetDatabase から読むときでも、このパッケージは焼いたものから読む。</summary>
		public bool ReadsBuiltInEditor;
	}

	/// <summary>フォルダの下のシェーダーを <c>shaders_&lt;名前&gt;</c> のバンドルに入れる。</summary>
	[Serializable]
	public sealed class AssetchelShaderGroup
	{
		/// <summary>空ならフォルダのパスから作る。</summary>
		public string Name;

		public DefaultAsset Folder;
	}

	/// <summary><c>Assets</c> の外に置く生データの規則。</summary>
	[Serializable]
	public sealed class AssetchelRawRule
	{
		/// <summary>プロジェクト直下からの相対パス。</summary>
		public string Folder;

		/// <summary><see cref="AssetchelKeyMode.FileName"/> か <see cref="AssetchelKeyMode.RelativePath"/>。</summary>
		public AssetchelKeyMode Key = AssetchelKeyMode.FileName;

		/// <summary>空なら全部のセット。</summary>
		public string[] BuildSets = Array.Empty<string>();
		public string Package = "base";
		public AssetchelEncryption Encryption = AssetchelEncryption.Default;
	}

	/// <summary>プロジェクトに 1 つ置く。</summary>
	[CreateAssetMenu(menuName = "Assetchel/Settings", fileName = "AssetchelSettings")]
	public sealed class AssetchelSettings : ScriptableObject
	{
		/// <summary>プロジェクト直下からの相対。その下にプラットフォームとセットのフォルダを切る。</summary>
		public string OutputRoot = "Library/AssetchelBuild";

		/// <summary>今の世代のほかに、出力先に残す世代の数。0 なら今の世代だけ。</summary>
		public int HistoryCount = 3;

		public AssetchelCompression Compression = AssetchelCompression.LZ4;
		public string[] BuildSets = { "development", "release", "demo" };
		public AssetchelVariant[] Variants = Array.Empty<AssetchelVariant>();
		public AssetchelAutoBundle AutoBundle = AssetchelAutoBundle.Individual;

		/// <summary>依存のシェーダーを、自動バンドルではなくシェーダーのバンドルに集める。</summary>
		public bool ShaderBundle = true;

		/// <summary>
		/// どれにも当たらないシェーダーは <c>shaders</c> に入れる。Fallback・UsePass・Dependency の名前でつながったシェーダーは
		/// 同じバンドルにまとめ、分け方をまたいだら、バンドル名の順で最初のものにする。
		/// </summary>
		public AssetchelShaderGroup[] ShaderGroups = Array.Empty<AssetchelShaderGroup>();

		/// <summary>組み込みシェーダーを 1 つのバンドルに集める。集めないと、使うバンドルごとに複製される。</summary>
		public bool BuiltinShaders = true;

		/// <summary>規則で指定しないときに暗号化するか。</summary>
		public bool Encrypt;

		/// <summary><see cref="IAssetchelCrypto"/> の実装のアセンブリ修飾名。パッケージごとに上書きできる。</summary>
		public string Crypto;

		public AssetchelRawRule[] Raws = Array.Empty<AssetchelRawRule>();
		public AssetchelFolderRule[] Rules = Array.Empty<AssetchelFolderRule>();

		/// <summary>どの規則でも対象から外す拡張子（<c>.lighting</c> の形）。大文字と小文字は区別しない。</summary>
		public string[] IgnoreExtensions = { ".lighting" };

		public AssetchelPackageDefinition[] Packages = { new AssetchelPackageDefinition { Name = "base" } };

		/// <summary>無ければ null。</summary>
		public static AssetchelSettings Find()
		{
			foreach (var guid in AssetDatabase.FindAssets("t:" + nameof(AssetchelSettings)))
			{
				var settings = AssetDatabase.LoadAssetAtPath<AssetchelSettings>(AssetDatabase.GUIDToAssetPath(guid));
				if (settings != null)
				{
					return settings;
				}
			}
			return null;
		}
	}
}