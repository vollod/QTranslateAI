using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace QTranslateAI.Native;

public sealed class CoreAudioDuckingService
{
    private readonly int _currentPid = Environment.ProcessId;
    private readonly object _lock = new();
    private readonly List<(AudioSessionControl Session, float OriginalLevel)> _duckedSessions = [];

    public void BeginDuck(float duckFactor = 0.25f)
    {
        lock (_lock)
        {
            RestoreInternal();
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var sessions = device.AudioSessionManager.Sessions;

                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    var pid = (int)session.GetProcessID;
                    if (pid == 0 || pid == _currentPid)
                    {
                        session.Dispose();
                        continue;
                    }

                    var currentVol = session.SimpleAudioVolume.Volume;
                    if (currentVol > 0.05f)
                    {
                        _duckedSessions.Add((session, currentVol));
                        session.SimpleAudioVolume.Volume = Math.Clamp(currentVol * duckFactor, 0.02f, 1.0f);
                    }
                    else
                    {
                        session.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Auto-Ducking warning: {ex.Message}");
            }
        }
    }

    public void EndDuck()
    {
        lock (_lock)
        {
            RestoreInternal();
        }
    }

    private void RestoreInternal()
    {
        foreach (var (session, original) in _duckedSessions)
        {
            try
            {
                session.SimpleAudioVolume.Volume = original;
            }
            catch
            {
                // Сессия могла завершиться во время воспроизведения
            }
            finally
            {
                session.Dispose();
            }
        }
        _duckedSessions.Clear();
    }
}