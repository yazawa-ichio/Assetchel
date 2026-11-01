using UnityEngine;

namespace Assetchel.Logger
{
	/// <summary>ログの出力先。<see cref="Log.Handler"/> に差し込む。</summary>
	public interface ILogOutput
	{
		void Log(LogLevel level, string tag, string message);

		void Log(Object context, LogLevel level, string tag, string message);
	}
}