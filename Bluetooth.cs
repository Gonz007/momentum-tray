using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace MomentumTray
{
    internal sealed class Bluetooth : IDisposable
    {
        private static readonly Guid Gaia = new Guid("a2129ff3-081b-4c45-8afe-469d9c4842ec");
        private static readonly IntPtr Invalid = new IntPtr(-1);
        private readonly IntPtr socket;
        private bool disposed;

        private Bluetooth(IntPtr socket) { this.socket = socket; }

        public static ulong FindHeadphones()
        {
            var query = new DeviceQuery { Size = Marshal.SizeOf(typeof(DeviceQuery)), Connected = true, Authenticated = true };
            var device = new DeviceInfo { Size = Marshal.SizeOf(typeof(DeviceInfo)) };
            IntPtr search = BluetoothFindFirstDevice(ref query, ref device);
            if (search == IntPtr.Zero) return 0;
            try
            {
                do
                {
                    if (device.Connected && string.Equals(device.Name, "MOMENTUM 4", StringComparison.OrdinalIgnoreCase))
                        return device.Address;
                    device.Size = Marshal.SizeOf(typeof(DeviceInfo));
                } while (BluetoothFindNextDevice(search, ref device));
                return 0;
            }
            finally { BluetoothFindDeviceClose(search); }
        }

        public static Bluetooth Open(ulong address, uint port = 0)
        {
            IntPtr data = Marshal.AllocHGlobal(512);
            try
            {
                int status = WSAStartup(0x0202, data);
                if (status != 0) throw new Win32Exception(status);
            }
            finally { Marshal.FreeHGlobal(data); }

            IntPtr handle = OpenSocket(32, 1, 3); // AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM
            try
            {
                if (handle == Invalid) ThrowSocketError();
                uint nonblocking = 1;
                if (ioctlsocket(handle, 0x8004667e, ref nonblocking) != 0) ThrowSocketError();
                var target = new SocketAddress { Family = 32, Address = address, Service = port == 0 ? Gaia : Guid.Empty, Port = port };
                if (connect(handle, ref target, Marshal.SizeOf(typeof(SocketAddress))) != 0)
                {
                    int error = WSAGetLastError();
                    if (error != 10035 && error != 10036 && error != 10037) throw new Win32Exception(error);
                    var write = new SocketSet { Count = 1, Socket = handle };
                    var fail = write;
                    var wait = new Timeval { Seconds = 5 };
                    int ready = select(0, IntPtr.Zero, ref write, ref fail, ref wait);
                    if (ready < 0) ThrowSocketError();
                    if (ready == 0) throw new TimeoutException("El canal Bluetooth tardó demasiado en abrirse.");
                    int size = sizeof(int);
                    if (getsockopt(handle, 0xffff, 0x1007, out error, ref size) != 0) ThrowSocketError();
                    if (error != 0) throw new Win32Exception(error);
                    if (fail.Count != 0) throw new IOException("El canal Bluetooth rechazó la conexión.");
                }
                nonblocking = 0;
                if (ioctlsocket(handle, 0x8004667e, ref nonblocking) != 0) ThrowSocketError();
                int timeout = 1600;
                if (setsockopt(handle, 0xffff, 0x1006, ref timeout, sizeof(int)) != 0 ||
                    setsockopt(handle, 0xffff, 0x1005, ref timeout, sizeof(int)) != 0) ThrowSocketError();
                return new Bluetooth(handle);
            }
            catch
            {
                if (handle != Invalid) closesocket(handle);
                WSACleanup();
                throw;
            }
        }

        public void Send(byte[] data)
        {
            while (data.Length > 0)
            {
                int count = send(socket, data, data.Length, 0);
                if (count < 0) ThrowSocketError();
                if (count == 0) throw new EndOfStreamException();
                if (count == data.Length) return;
                var remaining = new byte[data.Length - count];
                Array.Copy(data, count, remaining, 0, remaining.Length);
                data = remaining;
            }
        }

        public void ReadExactly(byte[] data)
        {
            int offset = 0;
            byte[] chunk = new byte[data.Length];
            while (offset < data.Length)
            {
                int count = recv(socket, chunk, data.Length - offset, 0);
                if (count < 0) ThrowSocketError();
                if (count == 0) throw new EndOfStreamException();
                Buffer.BlockCopy(chunk, 0, data, offset, count);
                offset += count;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            closesocket(socket);
            WSACleanup();
        }

        private static void ThrowSocketError() { throw new Win32Exception(WSAGetLastError()); }

        [StructLayout(LayoutKind.Sequential)] private struct DeviceQuery
        {
            public int Size;
            public bool Authenticated, Remembered, Unknown, Connected, IssueInquiry;
            public byte InquiryTimeout;
            public IntPtr Radio;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct DeviceInfo
        {
            public int Size;
            public ulong Address;
            public uint Class;
            public bool Connected, Remembered, Authenticated;
            public long LastSeenDate, LastSeenTime, LastUsedDate, LastUsedTime;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct SocketAddress
        {
            public ushort Family;
            public ulong Address;
            public Guid Service;
            public uint Port;
        }
        [StructLayout(LayoutKind.Sequential)] private struct SocketSet { public uint Count; public IntPtr Socket; }
        [StructLayout(LayoutKind.Sequential)] private struct Timeval { public int Seconds, Microseconds; }

        [DllImport("bthprops.cpl")] private static extern IntPtr BluetoothFindFirstDevice(ref DeviceQuery query, ref DeviceInfo device);
        [DllImport("bthprops.cpl")] private static extern bool BluetoothFindNextDevice(IntPtr search, ref DeviceInfo device);
        [DllImport("bthprops.cpl")] private static extern bool BluetoothFindDeviceClose(IntPtr search);
        [DllImport("ws2_32.dll")] private static extern int WSAStartup(ushort version, IntPtr data);
        [DllImport("ws2_32.dll")] private static extern int WSACleanup();
        [DllImport("ws2_32.dll")] private static extern int WSAGetLastError();
        [DllImport("ws2_32.dll", EntryPoint = "socket")] private static extern IntPtr OpenSocket(int family, int type, int protocol);
        [DllImport("ws2_32.dll")] private static extern int connect(IntPtr socket, ref SocketAddress address, int size);
        [DllImport("ws2_32.dll")] private static extern int ioctlsocket(IntPtr socket, uint command, ref uint value);
        [DllImport("ws2_32.dll")] private static extern int select(int ignored, IntPtr read, ref SocketSet write, ref SocketSet fail, ref Timeval wait);
        [DllImport("ws2_32.dll")] private static extern int setsockopt(IntPtr socket, int level, int option, ref int value, int length);
        [DllImport("ws2_32.dll")] private static extern int getsockopt(IntPtr socket, int level, int option, out int value, ref int length);
        [DllImport("ws2_32.dll")] private static extern int send(IntPtr socket, byte[] data, int length, int flags);
        [DllImport("ws2_32.dll")] private static extern int recv(IntPtr socket, [Out] byte[] data, int length, int flags);
        [DllImport("ws2_32.dll")] private static extern int closesocket(IntPtr socket);
    }
}
