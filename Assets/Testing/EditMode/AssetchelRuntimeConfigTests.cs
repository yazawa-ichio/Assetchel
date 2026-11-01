using Assetchel;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Assetchel.Tests
{
	public sealed class AssetchelRuntimeConfigTests
	{
		[Test]
		public void OverrideAddedInTheInspectorStartsFromTheDefaults()
		{
			var config = ScriptableObject.CreateInstance<AssetchelRuntimeConfig>();
			try
			{
				// インスペクターで空の配列に要素を足すのと同じ操作
				var serialized = new SerializedObject(config);
				serialized.FindProperty(nameof(AssetchelRuntimeConfig.Overrides)).arraySize = 1;
				serialized.ApplyModifiedProperties();

				var tuning = config.Overrides[0].Tuning;
				Assert.That(tuning.DownloadConcurrency, Is.EqualTo(config.Default.DownloadConcurrency), "The added override can download nothing");
				Assert.That(tuning.OpenConcurrency, Is.EqualTo(config.Default.OpenConcurrency));
				Assert.That(tuning.DownloadOnLoad, Is.EqualTo(config.Default.DownloadOnLoad));
			}
			finally
			{
				Object.DestroyImmediate(config);
			}
		}
	}
}