using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assetchel.Editor;
using Assetchel.Testing.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Assetchel.Tests
{
	[PrebuildSetup(typeof(AssetchelEditorTests.EnsureFixture))]
	public sealed class AssetchelSpriteAtlasTests
	{
		const string Root = "Assets/AssetchelAtlasTest";
		const string Work = "Temp/AssetchelAtlasBuild";

		/// <summary>アトラスにまとめたスプライトを、別々のバンドルから使っても、アトラスのテクスチャは 1 つだけになる。</summary>
		[Test]
		public void SpritesInAnAtlasShareOneAtlasTexture()
		{
			var mode = EditorSettings.spritePackerMode;
			var settings = Object.Instantiate(AssetDatabase.LoadAssetAtPath<AssetchelSettings>(AssetchelFixture.SettingsPath));
			var bundles = new List<AssetBundle>();
			try
			{
				EditorSettings.spritePackerMode = SpritePackerMode.SpriteAtlasV2;
				CreateSprites(2);
				var atlas = new SpriteAtlasAsset();
				atlas.Add(new Object[] { AssetDatabase.LoadAssetAtPath<DefaultAsset>(Root + "/Art") });
				SpriteAtlasAsset.Save(atlas, Root + "/Icons.spriteatlasv2");
				AssetDatabase.Refresh();
				var importer = (SpriteAtlasImporter)AssetImporter.GetAtPath(Root + "/Icons.spriteatlasv2");
				importer.includeInBuild = true;
				importer.SaveAndReimport();

				// 規則で入れるのはプレハブだけ。スプライトとアトラスは規則の外にある
				Directory.CreateDirectory(Root + "/Prefabs");
				for (var i = 0; i < 2; i++)
				{
					var gameObject = new GameObject("Icon" + i);
					gameObject.AddComponent<SpriteRenderer>().sprite = AssetDatabase.LoadAssetAtPath<Sprite>($"{Root}/Art/icon{i}.png");
					PrefabUtility.SaveAsPrefabAsset(gameObject, $"{Root}/Prefabs/Icon{i}.prefab");
					Object.DestroyImmediate(gameObject);
				}
				AssetDatabase.Refresh();
				settings.Rules = new[]
				{
					new AssetchelFolderRule
					{
						Folder = AssetDatabase.LoadAssetAtPath<DefaultAsset>(Root + "/Prefabs"),
						Rule = new AssetchelPackRuleData { Grouping = AssetchelGrouping.Asset, Key = AssetchelKeyMode.FileName, Package = "base" },
					},
				};
				settings.Raws = Array.Empty<AssetchelRawRule>();
				settings.Encrypt = false;
				AssetchelBuilder.Build(settings, settings.BuildSets[0], EditorUserBuildSettings.activeBuildTarget,
					new AssetchelBuildOptions { Output = Work, HistoryCount = 0 });

				foreach (var file in Directory.GetFiles(Path.GetFullPath(Work), "*.bundle"))
				{
					var bundle = AssetBundle.LoadFromFile(file);
					if (bundle != null)
					{
						bundles.Add(bundle);
					}
				}
				var textures = Enumerable.Range(0, 2)
					.Select(i => bundles.Select(b => b.LoadAsset<GameObject>($"{Root}/Prefabs/Icon{i}.prefab")).First(go => go != null))
					.Select(go => go.GetComponent<SpriteRenderer>().sprite.texture)
					.ToArray();
				Assert.That(textures[0], Is.Not.Null);
				Assert.That(textures[0], Is.SameAs(textures[1]), "The atlas texture was copied into each bundle that uses its sprites");
			}
			finally
			{
				foreach (var bundle in bundles)
				{
					bundle.Unload(true);
				}
				EditorSettings.spritePackerMode = mode;
				Object.DestroyImmediate(settings);
				AssetDatabase.DeleteAsset(Root);
				if (Directory.Exists(Work))
				{
					Directory.Delete(Work, true);
				}
			}
		}

		static void CreateSprites(int count)
		{
			Directory.CreateDirectory(Root + "/Art");
			for (var i = 0; i < count; i++)
			{
				var texture = new Texture2D(64, 64, TextureFormat.RGBA32, false);
				var pixels = new Color[64 * 64];
				for (var p = 0; p < pixels.Length; p++)
				{
					pixels[p] = new Color(i, 1 - i, 0.5f);
				}
				texture.SetPixels(pixels);
				File.WriteAllBytes($"{Root}/Art/icon{i}.png", texture.EncodeToPNG());
				Object.DestroyImmediate(texture);
			}
			AssetDatabase.Refresh();
			for (var i = 0; i < count; i++)
			{
				var importer = (TextureImporter)AssetImporter.GetAtPath($"{Root}/Art/icon{i}.png");
				importer.textureType = TextureImporterType.Sprite;
				importer.spriteImportMode = SpriteImportMode.Single;
				importer.SaveAndReimport();
			}
		}
	}
}