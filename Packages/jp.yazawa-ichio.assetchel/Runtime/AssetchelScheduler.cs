using System;
using System.Collections.Generic;
using Assetchel.Logger;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Assetchel
{
	/// <summary>
	/// PostLateUpdate の末尾に差し込み、同じフレームの Update で出した要求をそのフレームのうちに段へ流す。
	/// </summary>
	internal static class AssetchelScheduler
	{
		struct AssetchelTick
		{
		}

		static Action s_Tick;

		public static void Install(Action tick)
		{
			s_Tick = tick;
			var loop = PlayerLoop.GetCurrentPlayerLoop();
			if (Contains(loop))
			{
				return;
			}
			var systems = loop.subSystemList;
			for (var i = 0; i < systems.Length; i++)
			{
				if (systems[i].type != typeof(PostLateUpdate))
				{
					continue;
				}
				var children = new List<PlayerLoopSystem>(systems[i].subSystemList ?? Array.Empty<PlayerLoopSystem>())
				{
					new PlayerLoopSystem { type = typeof(AssetchelTick), updateDelegate = Run },
				};
				systems[i].subSystemList = children.ToArray();
			}
			PlayerLoop.SetPlayerLoop(loop);
		}

		public static void Uninstall()
		{
			s_Tick = null;
			var loop = PlayerLoop.GetCurrentPlayerLoop();
			if (!Contains(loop))
			{
				return;
			}
			var systems = loop.subSystemList;
			for (var i = 0; i < systems.Length; i++)
			{
				if (systems[i].subSystemList == null)
				{
					continue;
				}
				var children = new List<PlayerLoopSystem>(systems[i].subSystemList);
				if (children.RemoveAll(system => system.type == typeof(AssetchelTick)) > 0)
				{
					systems[i].subSystemList = children.ToArray();
				}
			}
			PlayerLoop.SetPlayerLoop(loop);
		}

		static bool Contains(PlayerLoopSystem loop)
		{
			if (loop.subSystemList == null)
			{
				return false;
			}
			foreach (var system in loop.subSystemList)
			{
				if (system.subSystemList == null)
				{
					continue;
				}
				foreach (var child in system.subSystemList)
				{
					if (child.type == typeof(AssetchelTick))
					{
						return true;
					}
				}
			}
			return false;
		}

		static void Run()
		{
			try
			{
				s_Tick?.Invoke();
			}
			catch (Exception exception)
			{
				Log.Error("{0}", exception);
			}
		}

		/// <summary>ドメインの再読み込みを切っている場合に、前回の Play の差し込みが残らないようにする。</summary>
		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		static void ResetOnPlay()
		{
			Uninstall();
		}
	}
}