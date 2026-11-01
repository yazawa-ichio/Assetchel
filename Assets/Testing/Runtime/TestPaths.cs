using System;
using System.IO;
using UnityEngine;

namespace Assetchel.Testing
{
	/// <summary>テストが使う、プロジェクト直下からのパス。</summary>
	public static class TestPaths
	{
		/// <summary>Player で読む、プロジェクトの場所を書いた Resources のテキスト。</summary>
		public const string ProjectRootResource = "AssetchelProjectRoot";

#if !UNITY_EDITOR
		static string s_ProjectRoot;
#endif

		public static string Project(string relative)
		{
			return Path.Combine(ProjectRoot(), relative);
		}

		static string ProjectRoot()
		{
#if UNITY_EDITOR
			return Directory.GetParent(Application.dataPath).FullName;
#else
			// Player はプロジェクトの外に焼かれるので、焼く前に書いておいた場所を使う
			if (s_ProjectRoot == null)
			{
				var asset = Resources.Load<TextAsset>(ProjectRootResource)
					?? throw new InvalidOperationException("The project root is not baked into the player: " + ProjectRootResource);
				s_ProjectRoot = asset.text.Trim();
			}
			return s_ProjectRoot;
#endif
		}
	}
}