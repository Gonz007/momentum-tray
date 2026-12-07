using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MomentumTray
{
    internal sealed class Headset : IDisposable
    {
        private readonly Bluetooth link;
        public Version Firmware { get; private set; }
        public string Model { get; private set; }

        public Headset(ulong address)
        {
            link = Bluetooth.Open(address);
            try
            {
                byte[] version = Request(0x1201);
                Firmware = new Version(Word(version, 0), Word(version, 2), Word(version, 4));
                Model = Encoding.UTF8.GetString(Request(0x1206)).TrimEnd('\0');
            }
            catch { link.Dispose(); throw; }
        }

        public int Battery() { return First(Request(0x0603)); }

        public Noise ReadNoise()
        {
            byte[] settings = Request(0x1a01);
            var noise = new Noise { Level = First(Request(0x1a03)), SupportsOff = Firmware >= new Version(2, 13, 32) };
            if (noise.SupportsOff) noise.Off = First(Request(0x1a05)) == 0;
            for (int i = 0; i + 1 < settings.Length; i += 2)
            {
                if (settings[i] == 1) noise.Wind = settings[i + 1];
                if (settings[i] == 3) noise.Adaptive = settings[i + 1] == 1;
            }
            noise.PauseInTransparency = ReadOptional(0x1801);
            return noise;
        }

        public void SetNoise(string mode, int level)
        {
            if (mode == "off")
            {
                if (Firmware >= new Version(2, 13, 32)) Request(0x1a04, 0);
                return;
            }
            if (Firmware >= new Version(2, 13, 32)) Request(0x1a04, 1);
            Request(0x1a00, 3, (byte)(mode == "adaptive" ? 1 : 0));
            if (level >= 0) Request(0x1a02, (byte)Math.Max(0, Math.Min(100, level)));
        }

        public Equalizer ReadEqualizer()
        {
            if (Firmware < new Version(3, 18, 0)) return null;
            byte[] config = Request(0x1000);
            if (config.Length < 3 || config[0] != 5 || (sbyte)config[1] >= (sbyte)config[2]) return null;
            var equalizer = new Equalizer
            {
                Minimum = (sbyte)config[1], Maximum = (sbyte)config[2],
                Mode = Word(Request(0x0804), 0), Bass = ReadOptional(0x1009)
            };
            for (byte band = 0; band < equalizer.Gains.Length; band++)
            {
                byte[] gain = Request(0x1002, band);
                if (gain.Length != 1 && (gain.Length != 2 || gain[0] != band)) throw new InvalidDataException();
                equalizer.Gains[band] = (sbyte)gain[gain.Length - 1];
            }
            return equalizer;
        }

        public void ApplyEqualizer(int[] gains)
        {
            var current = ReadEqualizer();
            if (current == null) throw new SettingUnavailable(SettingError.EqualizerUnsupported);
            for (byte band = 0; band < current.Gains.Length; band++)
            {
                int gain = Math.Min(current.Maximum, Math.Max(current.Minimum, gains[band]));
                if (gain != current.Gains[band]) Request(0x1001, band, unchecked((byte)gain));
            }
            if (current.Mode != 1) Request(0x0803, 0, 1);
        }

        public Connections ReadConnections()
        {
            int count = Word(Request(0x1400), 0);
            if (count > 64) throw new InvalidDataException();
            var connections = new Connections { Self = ReadOptional(0x1407) };
            for (byte index = 0; index < count; index++)
            {
                byte[] entry;
                try { entry = Request(0x1401, index); }
                catch (CommandRejected) { continue; }
                if (entry.Length < 3 || entry[0] != index) continue;
                string name = Encoding.UTF8.GetString(entry, 3, entry.Length - 3).TrimEnd('\0').Trim();
                connections.Peers.Add(new Peer { Index = index, Name = name, Connected = entry[2] != 0 });
            }
            return connections;
        }

        public void SetPeer(Peer chosen)
        {
            Connections current = ReadConnections();
            Peer peer = current.Peers.Find(item => item.SameDevice(chosen));
            if (peer == null || current.Self == -1 || current.Self == chosen.Index)
                throw new SettingUnavailable(SettingError.PairedDevicesChanged);
            if (peer.Connected == chosen.Connected) Request(peer.Connected ? 0x1403 : 0x1402, peer.Index);
        }

        public int ReadOptional(int command, params byte[] args)
        {
            try { return First(Request(command, args)); }
            catch (CommandRejected) { return -1; }
        }

        public byte[] Request(int command, params byte[] args)
        {
            byte[] frame = { 255, 3, 0, (byte)args.Length, 4, 149, (byte)(command >> 8), (byte)command };
            Array.Resize(ref frame, 8 + args.Length);
            Buffer.BlockCopy(args, 0, frame, 8, args.Length);
            link.Send(frame);
            var wait = Stopwatch.StartNew();
            byte[] marker = new byte[1];
            while (wait.ElapsedMilliseconds < 2500)
            {
                link.ReadExactly(marker);
                if (marker[0] != 255) continue;
                byte[] header = new byte[7];
                link.ReadExactly(header);
                if (header[0] != 3 || header[1] > 1) throw new InvalidDataException("Unsupported Bluetooth frame.");
                byte[] data = new byte[header[2]];
                link.ReadExactly(data);
                if (header[1] == 1) link.ReadExactly(marker);
                if (header[3] != 4 || header[4] != 149) continue;
                int response = header[5] * 256 + header[6];
                if (response == (command | 0x100)) return data;
                if (response == (command | 0x180)) throw new CommandRejected(command, data.Length == 0 ? -1 : data[0]);
            }
            throw new TimeoutException("The headphones did not respond in time.");
        }

        internal static int Word(byte[] data, int offset)
        {
            if (data.Length < offset + 2) throw new InvalidDataException();
            return data[offset] * 256 + data[offset + 1];
        }

        private static int First(byte[] data)
        {
            if (data.Length == 0) throw new InvalidDataException();
            return data[0];
        }

        public void Dispose() { link.Dispose(); }
    }

    internal sealed class CommandRejected : IOException
    {
        public readonly int Command, Error;

        public CommandRejected(int command, int error) : base(string.Format("The headphones rejected command {0:X4} with error {1}.", command, error))
        {
            Command = command;
            Error = error;
        }
    }

    internal enum SettingError { EqualizerUnsupported, PairedDevicesChanged }

    internal sealed class SettingUnavailable : InvalidOperationException
    {
        public readonly SettingError Reason;
        public SettingUnavailable(SettingError reason) : base(reason.ToString()) { Reason = reason; }
    }

    internal sealed class Noise { public int Level, Wind, PauseInTransparency; public bool Adaptive, Off, SupportsOff; }
    internal sealed class Equalizer { public int Minimum, Maximum, Mode, Bass; public readonly int[] Gains = new int[5]; }
    internal sealed class Connections
    {
        public int Self;
        public readonly List<Peer> Peers = new List<Peer>();

        public bool Matches(Connections previous)
        {
            if (previous == null || Self != previous.Self || Peers.Count != previous.Peers.Count) return false;
            for (int i = 0; i < Peers.Count; i++)
                if (!Peers[i].SameDevice(previous.Peers[i]) || Peers[i].Connected != previous.Peers[i].Connected) return false;
            return true;
        }
    }

    internal sealed class Peer
    {
        public byte Index;
        public string Name;
        public bool Connected;
        public bool SameDevice(Peer other) { return Index == other.Index && Name == other.Name; }
    }
}
