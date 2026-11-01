using UnityEngine;

namespace Assetchel.Logger
{
	/// <summary>Unity のコンソールへ出す。</summary>
	public class UnityDebugLogOutput : ILogOutput
	{
		readonly ILogger m_Logger;

		public UnityDebugLogOutput() : this(Debug.unityLogger)
		{
		}

		public UnityDebugLogOutput(ILogger logger)
		{
			m_Logger = logger;
		}

		public void Log(LogLevel level, string tag, string message)
		{
			if (m_Logger == null || !m_Logger.logEnabled)
			{
				return;
			}
			m_Logger.Log(ToLogType(level), Format(level, tag), message);
		}

		public void Log(Object context, LogLevel level, string tag, string message)
		{
			if (m_Logger == null || !m_Logger.logEnabled)
			{
				return;
			}
			m_Logger.Log(ToLogType(level), Format(level, tag), message, context);
		}

		static string Format(LogLevel level, string tag)
		{
			return $"[{tag}:{level}]";
		}

		static LogType ToLogType(LogLevel level)
		{
			switch (level)
			{
				case LogLevel.Error:
					return LogType.Error;
				case LogLevel.Warning:
					return LogType.Warning;
				default:
					return LogType.Log;
			}
		}
	}
}