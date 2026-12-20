using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Brutal.FmodApi;
using HarmonyLib;
using KSA;

namespace KsaMetal.Hooks.Optimizations;

// Sounds Kept on Disk, sounds_kept_on_disk (port-settings.toml). The game loads its sounds that aren't streamed from
// disk (GameAudio.CreateFmodSound) as FMOD samples: FMOD decodes each file into PCM held in memory of its own for the
// session, about 145 MB in all (the engines', the wind's and the interior's loops, decoded from Ogg Vorbis at about ten
// times their size). A prefix decodes such a sound once as the game does, keeps its PCM in a copy in KSA Metal's cache
// folder (sounds/, named after the file's content, the mode the game decodes it with and FMOD's version, so every app
// and install with the same sound shares one copy), and gives FMOD that copy mapped from the file (Mode.OpenMemoryPoint
// and OpenRaw, with the PCM's format, channels and rate): FMOD plays it in place, the same samples, and macOS can let
// go of the pages and read them back. Later starts map the copy without decoding. A sound whose copy can't be written
// or read, doesn't match, or that FMOD won't take mapped loads as the game loads it (the first is logged), and its copy
// is made again at the next start; an error of the hook's own fails it, and that sound and every one after it load as
// the game loads them. Copies unused for 60 days (an older game) are deleted when the game starts, as the KTX shim's
// are.
[Hook(Phase.Default, Switch = nameof(Settings.SoundsKeptOnDisk))]
internal static class SoundsOnDisk
{
    private const int HeaderBytes = 32;
    // Zeros after the PCM, inside the mapping, for whatever FMOD reads past the last sample when it interpolates
    private const int TailBytes = 64;
    private static readonly List<(MemoryMappedFile File, MemoryMappedViewAccessor View)> Maps = new();
    private static string _folder = "";
    private static uint _version;
    private static long _bytes;
    private static int _count, _fallbacks;
    private static bool _failed;

    public static string Apply(Harmony harmony)
    {
        var create = Find.Method(typeof(GameAudio), nameof(GameAudio.CreateFmodSound));
        harmony.Patch(create, prefix: new HarmonyMethod(typeof(SoundsOnDisk), nameof(Creating)));
        var home = Environment.GetEnvironmentVariable("HOME") ?? "";
        var root = Settings.CacheDir is { Length: > 0 } dir ? dir
            : Path.Combine(home, "Library", "Caches", "Kitten Space Agency");
        _folder = Path.Combine(root, "sounds");
        Task.Run(Clean);
        return "on";
    }

    private static unsafe bool Creating(SoundFileReference soundReference, ref Sound sound, ref Result result, ref bool __result)
    {
        if (_failed || soundReference.StreamFromDisk)
            return true;
        string? file = null;
        try
        {
            if (_version == 0 && GameAudio.System.TryGetVersion(out var version, out _) == Result.Ok)
                _version = version;
            var path = soundReference.ModPath;
            file = CopyPath(path, soundReference.Mode);
            if (file == null || !(File.Exists(file) || Decode(path, soundReference.Mode, file)))
                return true;
            var (pcm, header, mapping) = Map(file);
            var info = new CreateSoundExInfo
            {
                Length = header.Bytes, NumChannels = header.Channels, DefaultFrequency = header.Frequency,
                Format = (SoundFormat)header.Format,
            };
            var mode = soundReference.Mode | Mode.OpenMemoryPoint | Mode.OpenRaw;
            var made = GameAudio.System.TryCreateSound(new ReadOnlySpan<byte>((void*)pcm, (int)header.Bytes), mode, in info,
                out var mapped);
            if (made != Result.Ok)
            {
                Unmap(mapping);
                throw new InvalidDataException($"FMOD: {made}");
            }
            try
            {
                soundReference.LoopData?.Apply(mapped);
            }
            catch
            {
                mapped.TryRelease();
                Unmap(mapping);
                throw;
            }
            sound = mapped;
            result = made;
            lock (Maps)
            {
                _bytes += header.Bytes;
                if (++_count % 10 == 0)
                    Hooks.Log($"{nameof(SoundsOnDisk)}: {_count} sounds mapped, {_bytes >> 20} MB");
            }
            __result = true;
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // This sound's: the copy, the cache folder, or FMOD's answer to it
            if (_fallbacks++ == 0)
                Hooks.Log($"{nameof(SoundsOnDisk)}: {Path.GetFileName(soundReference.ModPath)} loads as the game loads it ({Hooks.Describe(e)}); others like it aren't logged");
            Delete(file);
            return true;
        }
        catch (Exception e)
        {
            _failed = true;
            Hooks.Fail(nameof(SoundsOnDisk), e);
            Delete(file);
            return true;
        }
    }

    // A copy that isn't played: made again at the next start (one that can't be deleted, a cache folder that can't be
    // written, is checked again then)
    private static void Delete(string? file)
    {
        try
        {
            if (file != null)
                File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Magic, Bytes;
        public int Format, Channels, Frequency, Reserved0, Reserved1, Reserved2;
    }

    private const uint Magic = 0x444E534B;  // "KSND"

    // The copy's name: the file's content (SHA-256, the first 16 bytes), the mode the game decodes it with and FMOD's
    // version. Read whole at every start: about 30 MB for the game's sounds, about 20 ms on an M5
    private static string? CopyPath(string path, Mode mode)
    {
        if (!File.Exists(path))
            return null;
        Span<byte> hash = stackalloc byte[32];
        using (var stream = File.OpenRead(path))
            SHA256.HashData(stream, hash);
        return Path.Combine(_folder, $"{Convert.ToHexStringLower(hash[..16])}-{(uint)mode:x}-{_version:x}");
    }

    // FMOD decodes the file as the game has it decode it (a sample in memory); its PCM goes to the copy
    private static unsafe bool Decode(string path, Mode mode, string file)
    {
        var data = File.ReadAllBytes(path);
        var info = new CreateSoundExInfo { Length = (uint)data.Length };
        if (GameAudio.System.TryCreateSound(new ReadOnlySpan<byte>(data), mode | Mode.OpenMemory, in info, out var sound) != Result.Ok)
            return false;
        try
        {
            if (sound.TryGetFormat(out _, out var format, out var channels, out _) != Result.Ok ||
                sound.TryGetDefaults(out var frequency, out _) != Result.Ok ||
                sound.TryGetLength(out var bytes, Brutal.FmodApi.TimeUnit.PcmBytes) != Result.Ok || bytes == 0 ||
                format is not (SoundFormat.Pcm8 or SoundFormat.Pcm16 or SoundFormat.Pcm24 or SoundFormat.Pcm32 or SoundFormat.PcmFloat) ||
                sound.TryLock(0, bytes, out var p1, out var p2, out var l1, out var l2) != Result.Ok)
                return false;
            try
            {
                if (l1 + l2 != bytes)
                    return false;
                var header = new Header
                {
                    Magic = Magic, Bytes = bytes, Format = (int)format, Channels = channels, Frequency = (int)frequency,
                };
                Directory.CreateDirectory(_folder);
                var temp = $"{file}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
                {
                    stream.Write(new ReadOnlySpan<byte>(&header, HeaderBytes));
                    stream.Write(new ReadOnlySpan<byte>((void*)p1, (int)l1));
                    if (l2 > 0)
                        stream.Write(new ReadOnlySpan<byte>((void*)p2, (int)l2));
                    stream.Write(stackalloc byte[TailBytes]);
                }
                File.Move(temp, file, overwrite: true);
                return true;
            }
            finally
            {
                sound.TryUnlock(p1, p2, l1, l2);
            }
        }
        finally
        {
            sound.TryRelease();
        }
    }

    // The copy mapped (private, copy on write) for the session: the PCM's start, the header, checked, and the mapping
    private static unsafe (nint Pcm, Header Header, (MemoryMappedFile File, MemoryMappedViewAccessor View) Mapping) Map(string file)
    {
        var length = new FileInfo(file).Length;
        var mapped = MemoryMappedFile.CreateFromFile(file, FileMode.Open, null, 0, MemoryMappedFileAccess.CopyOnWrite);
        MemoryMappedViewAccessor view;
        try
        {
            view = mapped.CreateViewAccessor(0, length, MemoryMappedFileAccess.CopyOnWrite);
        }
        catch
        {
            mapped.Dispose();
            throw;
        }
        byte* start = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
        var header = *(Header*)start;
        if (header.Magic != Magic || header.Bytes + (long)HeaderBytes + TailBytes != length ||
            header.Channels is < 1 or > 32 || header.Frequency <= 0 ||
            (SoundFormat)header.Format is not (SoundFormat.Pcm8 or SoundFormat.Pcm16 or SoundFormat.Pcm24 or SoundFormat.Pcm32 or SoundFormat.PcmFloat))
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.Dispose();
            mapped.Dispose();
            File.Delete(file);
            throw new InvalidDataException("its copy doesn't match, made again next start");
        }
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow);  // used now
        lock (Maps)
            Maps.Add((mapped, view));  // mapped while the game runs: FMOD plays from it
        return ((nint)(start + HeaderBytes), header, (mapped, view));
    }

    // A mapping FMOD didn't take
    private static void Unmap((MemoryMappedFile File, MemoryMappedViewAccessor View) mapping)
    {
        lock (Maps)
            Maps.Remove(mapping);
        mapping.View.SafeMemoryMappedViewHandle.ReleasePointer();
        mapping.View.Dispose();
        mapping.File.Dispose();
    }

    // Copies no start used in 60 days, and temporary files a failed write left a day ago
    private static void Clean()
    {
        try
        {
            if (!Directory.Exists(_folder))
                return;
            foreach (var file in Directory.EnumerateFiles(_folder))
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(file);
                if (age > TimeSpan.FromDays(60) || Path.GetFileName(file).Contains('.') && age > TimeSpan.FromDays(1))
                    File.Delete(file);
            }
        }
        catch (Exception e)
        {
            Hooks.Log($"{nameof(SoundsOnDisk)}: cleaning the copies, {Hooks.Describe(e)}");
        }
    }
}
