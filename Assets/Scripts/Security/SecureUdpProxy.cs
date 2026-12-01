using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CarCombat
{
    /// <summary>
    /// Прокси между Unity Transport и сетью. На порту 7777 видны только KEY_EXCHANGE и ENCRYPTED.
    /// Игровые датаграммы ходят открытыми лишь по петле 127.0.0.1.
    /// </summary>
    public static class SecureUdpProxy
    {
        public const int PublicPort = 7777;
        public const int InternalPort = 17777;

        static readonly ConcurrentQueue<string> logs = new ConcurrentQueue<string>();
        static readonly object gate = new object();
        static readonly List<Door> doors = new List<Door>();

        static Socket listener;
        static Thread listenerThread;
        static Socket plain;
        static Socket remote;
        static Thread clientThread;
        static volatile bool running;
        static readonly object sendGate = new object();
        static Session clientSession;
        static IPEndPoint serverEndPoint;
        static IPEndPoint unityEndPoint;
        static readonly ConcurrentQueue<byte[]> toServer = new ConcurrentQueue<byte[]>();
        static readonly ConcurrentQueue<byte[]> toGame = new ConcurrentQueue<byte[]>();

        public static bool IsRunning { get; private set; }

        public static bool StartHost()
        {
            Stop();
            TrafficCipher.CheckVectors();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(IPAddress.Any, PublicPort));
            }
            catch (SocketException)
            {
                socket.Dispose();
                return false;
            }

            listener = socket;
            running = true;
            IsRunning = true;
            listenerThread = new Thread(Listen) { IsBackground = true, Name = "CarCombatSecureHost" };
            listenerThread.Start();
            return true;
        }

        public static bool StartClient(string host, out int localPort)
        {
            localPort = 0;
            Stop();
            TrafficCipher.CheckVectors();
            if (!TryResolve(host, out var address))
                return false;

            plain = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            plain.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            localPort = ((IPEndPoint)plain.LocalEndPoint).Port;
            remote = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            serverEndPoint = new IPEndPoint(address, PublicPort);
            TrafficCipher.GenerateKeyPair(out var privateKey, out var publicKey);
            clientSession = new Session(privateKey, publicKey, serverEndPoint);
            running = true;
            IsRunning = true;
            clientThread = new Thread(RunClient) { IsBackground = true, Name = "CarCombatSecureClient" };
            clientThread.Start();
            return true;
        }

        public static void Stop()
        {
            running = false;
            IsRunning = false;
            Close(ref listener);
            Close(ref plain);
            Close(ref remote);
            lock (gate)
            {
                for (int i = 0; i < doors.Count; i++)
                    doors[i].Dispose();
                doors.Clear();
            }

            Join(listenerThread);
            Join(clientThread);
            listenerThread = null;
            clientThread = null;
            clientSession = null;
            unityEndPoint = null;
            while (toServer.TryDequeue(out _))
            {
            }

            while (toGame.TryDequeue(out _))
            {
            }
        }

        public static bool TryTakeLog(out string line)
        {
            return logs.TryDequeue(out line);
        }

        static void Listen()
        {
            var buffer = new byte[8192];
            while (running)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int length;
                try
                {
                    length = listener.ReceiveFrom(buffer, ref from);
                }
                catch (SocketException)
                {
                    if (!running)
                        return;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                Accept(buffer, length, (IPEndPoint)from);
            }
        }

        static void Accept(byte[] buffer, int length, IPEndPoint from)
        {
            if (!TrafficCipher.TryReadHeader(buffer, length, out var type, out _))
                return;
            var door = FindDoor(from);
            if (type == TrafficCipher.KeyExchangeType)
            {
                if (length != TrafficCipher.HeaderLength + TrafficCipher.KeyLength)
                    return;
                var peer = new byte[TrafficCipher.KeyLength];
                Buffer.BlockCopy(buffer, TrafficCipher.HeaderLength, peer, 0, peer.Length);
                if (door != null && SameKey(door.Session.PeerPublic, peer))
                {
                    Send(listener, door.Session.Hello, from);
                    return;
                }

                if (door != null)
                    RemoveDoor(door);
                TrafficCipher.GenerateKeyPair(out var mine, out var minePublic);
                var key = new byte[TrafficCipher.KeyLength];
                if (!TrafficCipher.DeriveSessionKey(mine, peer, key))
                {
                    Note("AUTH_FAIL " + from + " нулевой общий секрет");
                    return;
                }

                var session = new Session(mine, minePublic, from)
                {
                    PeerPublic = peer,
                    Key = key
                };
                session.Hello = TrafficCipher.BuildKeyExchange(1, minePublic);
                var created = new Door(from, session);
                lock (gate)
                    doors.Add(created);
                Send(listener, session.Hello, from);
                Note("Ключ согласован с " + from);
                return;
            }

            if (door == null || door.Session.Key == null)
                return;
            if (!TrafficCipher.TryOpen(buffer, length, door.Session.Key, out var plainBytes))
            {
                Note("AUTH_FAIL " + from);
                return;
            }

            if (!door.Session.RememberNonce(buffer, length))
            {
                Note("REPLAY " + from);
                return;
            }

            try
            {
                door.Relay.SendTo(plainBytes, new IPEndPoint(IPAddress.Loopback, InternalPort));
            }
            catch (SocketException)
            {
            }
        }

        static void PumpDoor(Door door)
        {
            var buffer = new byte[8192];
            while (running && door.Alive)
            {
                int length;
                try
                {
                    length = door.Relay.Receive(buffer);
                }
                catch (SocketException)
                {
                    if (!door.Alive || !running)
                        return;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                var copy = new byte[length];
                Buffer.BlockCopy(buffer, 0, copy, 0, length);
                var packet = door.Session.Seal(copy, TrafficCipher.ServerToClient);
                Send(listener, packet, door.Remote);
            }
        }

        static void RunClient()
        {
            var buffer = new byte[8192];
            int nextHello = Environment.TickCount;
            while (running)
            {
                if (clientSession.Key == null && unchecked(Environment.TickCount - nextHello) >= 0)
                {
                    Send(remote, clientSession.Hello, serverEndPoint);
                    nextHello = unchecked(Environment.TickCount + 200);
                }

                ReadSide(plain, buffer, true);
                ReadSide(remote, buffer, false);
                Thread.Sleep(1);
            }
        }

        static void ReadSide(Socket socket, byte[] buffer, bool fromGame)
        {
            if (socket == null || clientSession == null)
                return;
            try
            {
                if (socket.Available == 0)
                    return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int length;
            try
            {
                length = socket.ReceiveFrom(buffer, ref from);
            }
            catch (SocketException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (fromGame)
            {
                unityEndPoint = (IPEndPoint)from;
                var copy = new byte[length];
                Buffer.BlockCopy(buffer, 0, copy, 0, length);
                if (clientSession.Key == null)
                    toServer.Enqueue(copy);
                else
                    ForwardToServer(copy);
                FlushToGame();
                return;
            }

            if (!TrafficCipher.TryReadHeader(buffer, length, out var type, out _))
                return;
            if (type == TrafficCipher.KeyExchangeType)
            {
                if (length != TrafficCipher.HeaderLength + TrafficCipher.KeyLength || clientSession.Key != null)
                    return;
                var peer = new byte[TrafficCipher.KeyLength];
                Buffer.BlockCopy(buffer, TrafficCipher.HeaderLength, peer, 0, peer.Length);
                var key = new byte[TrafficCipher.KeyLength];
                if (!TrafficCipher.DeriveSessionKey(clientSession.PrivateKey, peer, key))
                {
                    Note("AUTH_FAIL " + from + " нулевой общий секрет");
                    return;
                }

                clientSession.PeerPublic = peer;
                clientSession.Key = key;
                Note("Ключ согласован с " + serverEndPoint);
                FlushToServer();
                return;
            }

            if (clientSession.Key == null)
                return;
            if (!TrafficCipher.TryOpen(buffer, length, clientSession.Key, out var plainBytes))
            {
                Note("AUTH_FAIL " + from);
                return;
            }

            if (!clientSession.RememberNonce(buffer, length))
            {
                Note("REPLAY " + from);
                return;
            }

            if (unityEndPoint == null)
            {
                toGame.Enqueue(plainBytes);
                return;
            }

            try
            {
                plain.SendTo(plainBytes, unityEndPoint);
            }
            catch (SocketException)
            {
            }
        }

        static void ForwardToServer(byte[] plainBytes)
        {
            var packet = clientSession.Seal(plainBytes, TrafficCipher.ClientToServer);
            Send(remote, packet, serverEndPoint);
        }

        static void FlushToServer()
        {
            while (toServer.TryDequeue(out var waiting))
                ForwardToServer(waiting);
        }

        static void FlushToGame()
        {
            if (plain == null || unityEndPoint == null)
                return;
            while (toGame.TryDequeue(out var waiting))
            {
                try
                {
                    plain.SendTo(waiting, unityEndPoint);
                }
                catch (SocketException)
                {
                    return;
                }
            }
        }

        static void Send(Socket socket, byte[] packet, IPEndPoint to)
        {
            if (socket == null || packet == null || to == null)
                return;
            try
            {
                lock (sendGate)
                    socket.SendTo(packet, to);
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        static Door FindDoor(IPEndPoint remoteEndPoint)
        {
            lock (gate)
            {
                for (int i = 0; i < doors.Count; i++)
                {
                    if (doors[i].Remote.Equals(remoteEndPoint))
                        return doors[i];
                }
            }

            return null;
        }

        static void RemoveDoor(Door door)
        {
            door.Alive = false;
            lock (gate)
                doors.Remove(door);
            door.Dispose();
        }

        static bool TryResolve(string host, out IPAddress address)
        {
            address = null;
            if (string.IsNullOrWhiteSpace(host))
                return false;
            IPAddress[] found;
            try
            {
                found = Dns.GetHostAddresses(host.Trim());
            }
            catch (SocketException)
            {
                return false;
            }

            for (int i = 0; i < found.Length; i++)
            {
                if (found[i].AddressFamily == AddressFamily.InterNetwork)
                {
                    address = found[i];
                    return true;
                }
            }

            return false;
        }

        static bool SameKey(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int diff = 0;
            for (int i = 0; i < left.Length; i++)
                diff |= left[i] ^ right[i];
            return diff == 0;
        }

        static void Close(ref Socket socket)
        {
            var current = socket;
            socket = null;
            if (current == null)
                return;
            try
            {
                current.Close();
            }
            catch (SocketException)
            {
            }
        }

        static void Join(Thread thread)
        {
            if (thread != null && thread.IsAlive)
                thread.Join(400);
        }

        static void Note(string line)
        {
            logs.Enqueue(line);
        }

        sealed class Session
        {
            public readonly byte[] PrivateKey;
            public readonly byte[] PublicKey;
            public byte[] PeerPublic;
            public byte[] Key;
            public byte[] Hello;
            readonly HashSet<ulong> seen = new HashSet<ulong>();
            ushort sequence = 1;
            ulong counter;

            public Session(byte[] privateKey, byte[] publicKey, IPEndPoint remote)
            {
                PrivateKey = privateKey;
                PublicKey = publicKey;
                Hello = TrafficCipher.BuildKeyExchange(sequence, publicKey);
            }

            public byte[] Seal(byte[] plainBytes, byte direction)
            {
                counter++;
                sequence++;
                return TrafficCipher.BuildEncrypted(sequence, Key, counter, plainBytes, direction);
            }

            public bool RememberNonce(byte[] packet, int length)
            {
                int nonce = TrafficCipher.HeaderLength;
                if (packet == null || length < nonce + TrafficCipher.NonceLength)
                    return false;
                ulong value = 0;
                for (int i = 0; i < 8; i++)
                    value |= (ulong)packet[nonce + 4 + i] << (8 * i);
                ulong token = value | ((ulong)packet[nonce] << 56);
                lock (seen)
                    return seen.Add(token);
            }
        }

        sealed class Door
        {
            public readonly IPEndPoint Remote;
            public readonly Session Session;
            public readonly Socket Relay;
            public volatile bool Alive = true;
            readonly Thread thread;

            public Door(IPEndPoint remote, Session session)
            {
                Remote = remote;
                Session = session;
                Relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                Relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                thread = new Thread(() => PumpDoor(this)) { IsBackground = true, Name = "CarCombatSecureDoor" };
                thread.Start();
            }

            public void Dispose()
            {
                Alive = false;
                try
                {
                    Relay.Close();
                }
                catch (SocketException)
                {
                }
            }
        }
    }
}
