#if UNITY_EDITOR_WIN
using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RoomXR
{
    // Called on the writer thread. Implementations must not block or call Unity.
    internal interface IInteractionMirror : IDisposable
    {
        void Send(string json);
    }

    internal sealed class UdpInteractionMirror : IInteractionMirror
    {
        readonly IPEndPoint endpoint;
        readonly MemoryStream packet = new MemoryStream(1200);
        UdpClient socket;

        internal UdpInteractionMirror(IPEndPoint endpoint) => this.endpoint = endpoint;

        public void Send(string json)
        {
            if (socket == null)
            {
                socket = new UdpClient(endpoint.AddressFamily);
                socket.Client.Blocking = false;
            }
            packet.SetLength(0);
            packet.WriteByte((byte)'I');
            packet.WriteByte((byte)'X');
            packet.WriteByte(1);
            var bytes = Encoding.UTF8.GetBytes(json);
            using (var stream = new DeflateStream(packet, CompressionLevel.Fastest, true))
                stream.Write(bytes, 0, bytes.Length);
            socket.Send(packet.GetBuffer(), (int)packet.Length, endpoint);
        }

        public void Dispose()
        {
            socket?.Dispose();
            packet.Dispose();
        }
    }
}
#endif
