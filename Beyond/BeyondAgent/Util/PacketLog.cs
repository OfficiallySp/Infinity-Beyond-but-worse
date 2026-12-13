using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace BeyondAgent.Util
{
    /// <summary>
    /// Always-on persistent JSONL log of every observed packet. Format matches
    /// the AQWI-Bot proxy's packets.jsonl so existing analysis tools
    /// (state.py PacketTail, gui.py) keep working without changes:
    ///
    ///   {"ts": <float>, "dir": "c2s"|"s2c", "ok": true, "pkt": {...},
    ///    "src": "mod"?  // present for spoofed/injected packets only}
    ///
    /// Written to the standalone launcher/UserData/Beyond/packets.jsonl so collaborators
    /// can find it next to other the standalone launcher output.
    ///
    /// The file is capped. At MaxBytes it is renamed to packets.prev.jsonl,
    /// replacing the one before it, and a new packets.jsonl is started, so
    /// the pair stays near twice the cap however long the game runs.
    /// </summary>
    public static class PacketLog
    {
        private const long MaxBytes = 64L * 1024 * 1024;
        // How often a session looks at the size of the file it is writing,
        // and how long it waits after a roll that didn't work.
        private const int CheckIntervalMs = 2000;
        private const int RollRetryMs = 30000;
        // Big enough that a typical packet reaches the file in one write.
        private const int WriterBufferChars = 16 * 1024;

        private static FileStream _stream;
        private static StreamWriter _fh;
        private static readonly object _lock = new();
        public static bool Enabled = true;
        public static string LogPath { get; private set; }
        private static string _prevPath;
        private static string _rollLockPath;
        private static bool _ready;
        private static int _nextCheckTick;
        private static bool _rollFailureLogged;

        // Drop exact-duplicate writes within a short window. Root cause is
        // upstream — either the game's network callback re-entering with the
        // same buffer or a double Harmony patch — but the dedup keeps the
        // log readable while we investigate.
        private static string _lastRaw;
        private static double _lastTs;

        public static void Init()
        {
            try
            {
                string dir = Path.Combine(BeyondEnv.UserDataDirectory, "Beyond");
                System.IO.Directory.CreateDirectory(dir);
                LogPath = Path.Combine(dir, "packets.jsonl");
                _prevPath = Path.Combine(dir, "packets.prev.jsonl");
                _rollLockPath = Path.Combine(dir, "packets.roll.lock");
                lock (_lock)
                {
                    Open();
                    // A file left over the cap by an older build rolls now.
                    CheckFile();
                    _ready = true;
                }
                BeyondLog.Msg($"[PacketLog] writing to {LogPath}");
            }
            catch (Exception ex)
            {
                BeyondLog.Error($"[PacketLog] init failed: {ex.Message}");
                Enabled = false;
            }
        }

        /// <summary>
        /// Append one packet to the log. rawJson should already be a valid
        /// JSON object (the on-wire bytes for real packets, or our synthetic
        /// payload for spoofs); we don't re-parse it, just frame it.
        /// </summary>
        public static void Write(string direction, string rawJson, bool synthetic = false)
        {
            if (!Enabled || !_ready || string.IsNullOrEmpty(rawJson))
            {
                return;
            }

            double ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            lock (_lock)
            {
                // Dedup: skip if identical bytes arrived within 50ms (real
                // back-to-back packets at higher rates can repeat, but never
                // with byte-for-byte equality unless something's firing twice).
                if (_lastRaw == rawJson && (ts - _lastTs) < 0.05)
                {
                    return;
                }

                _lastRaw = rawJson;
                _lastTs = ts;
                try
                {
                    if (unchecked(Environment.TickCount - _nextCheckTick) >= 0)
                    {
                        CheckFile();
                    }
                    if (_fh == null)
                    {
                        return;
                    }

                    // Piece by piece into the writer's buffer, so the packet
                    // isn't copied into a line string first — shop and quest
                    // lists run to hundreds of KB. One flush per packet keeps
                    // the file current for tools tailing it, and complete if
                    // the game dies.
                    _fh.Write("{\"ts\":");
                    _fh.Write(ts.ToString("F3", CultureInfo.InvariantCulture));
                    _fh.Write(",\"dir\":\"");
                    _fh.Write(direction);
                    _fh.Write("\",\"ok\":true,\"pkt\":");
                    _fh.Write(rawJson);
                    _fh.WriteLine(synthetic ? ",\"src\":\"mod\"}" : "}");
                    _fh.Flush();
                }
                catch (Exception ex) { BeyondLog.Error($"[PacketLog] write failed: {ex.Message}"); }
            }
        }

        public static void Close()
        {
            lock (_lock)
            {
                _ready = false;
                CloseFile();
            }
        }

        // Every session of the game appends to this one file, so the roll has
        // to work with the others still writing. Call under _lock.
        //
        // The session that finds the file over the cap renames it; the others
        // keep a handle on the renamed file, see on their next check that it
        // is (still) over the cap, and come through here too — where they find
        // the new file under the cap and simply join it.
        private static void CheckFile()
        {
            _nextCheckTick = unchecked(Environment.TickCount + CheckIntervalMs);
            if (_stream == null)
            {
                Open();
            }
            // Asked of the handle, not the path: it is the size of the file
            // this session is really writing to, other sessions included.
            if (_stream.Length < MaxBytes)
            {
                return;
            }

            CloseFile();
            try
            {
                FileStream turn;
                try
                {
                    // Held only for the rename, so two sessions can't both
                    // roll and throw away the file the other just kept.
                    turn = new FileStream(_rollLockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                }
                catch (IOException)
                {
                    // Another session is rolling right now.
                    return;
                }

                using (turn)
                {
                    Open();
                    bool full = _stream.Length >= MaxBytes;
                    CloseFile();
                    if (full)
                    {
                        File.Delete(_prevPath);
                        File.Move(LogPath, _prevPath);
                    }
                }
                try { File.Delete(_rollLockPath); } catch { }
            }
            catch (Exception ex)
            {
                // Usually another program has one of the two files open
                // without sharing delete access. Carry on in the same file.
                _nextCheckTick = unchecked(Environment.TickCount + RollRetryMs);
                if (!_rollFailureLogged)
                {
                    _rollFailureLogged = true;
                    BeyondLog.Warning($"[PacketLog] couldn't roll {LogPath}, will keep trying: {ex.Message}");
                }
            }
            finally
            {
                if (_stream == null)
                {
                    Open();
                }
            }
        }

        // Delete sharing is what lets another session rename the file out
        // from under this handle.
        private static void Open()
        {
            FileStream stream = new(LogPath, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            _fh = new StreamWriter(stream, new UTF8Encoding(false), WriterBufferChars);
            _stream = stream;
        }

        private static void CloseFile()
        {
            StreamWriter fh = _fh;
            _fh = null;
            _stream = null;
            try { fh?.Dispose(); } catch { }
        }
    }
}
