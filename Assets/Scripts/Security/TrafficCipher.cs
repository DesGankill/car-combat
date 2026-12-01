using System;
using System.Numerics;
using System.Security.Cryptography;

namespace CarCombat
{
    /// <summary>
    /// X25519, HKDF-SHA256 и AES-256-GCM для UDP-датаграмм.
    /// Заголовок типа и номера остаётся открытым и входит в AAD.
    /// </summary>
    public static class TrafficCipher
    {
        public const byte KeyExchangeType = 10;
        public const byte EncryptedType = 11;
        public const byte ClientToServer = 1;
        public const byte ServerToClient = 2;
        public const int KeyLength = 32;
        public const int NonceLength = 12;
        public const int TagLength = 16;
        public const int HeaderLength = 3;

        static readonly byte[] Info = System.Text.Encoding.ASCII.GetBytes("game-udp-v1");
        static readonly BigInteger Field = (BigInteger.One << 255) - 19;
        static readonly byte[] BasePoint = MakeBasePoint();
        static bool vectorsReady;

        public static void GenerateKeyPair(out byte[] privateKey, out byte[] publicKey)
        {
            privateKey = new byte[KeyLength];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(privateKey);
            publicKey = X25519(privateKey, BasePoint);
        }

        public static bool DeriveSessionKey(byte[] myPrivate, byte[] peerPublic, byte[] keyOut)
        {
            if (myPrivate == null || peerPublic == null || keyOut == null)
                return false;
            if (myPrivate.Length != KeyLength || peerPublic.Length != KeyLength || keyOut.Length != KeyLength)
                return false;
            var secret = X25519(myPrivate, peerPublic);
            var zero = true;
            for (int i = 0; i < secret.Length; i++)
                zero &= secret[i] == 0;
            if (zero)
                return false;
            var okm = Hkdf(secret, new byte[KeyLength], Info, KeyLength);
            Buffer.BlockCopy(okm, 0, keyOut, 0, KeyLength);
            return true;
        }

        public static byte[] EncryptAES(byte[] key, ulong counter, byte[] plain, byte[] aad, byte direction)
        {
            if (key == null || key.Length != KeyLength)
                throw new ArgumentException("Нужен ключ AES-256.");
            plain = plain ?? Array.Empty<byte>();
            aad = aad ?? Array.Empty<byte>();
            var nonce = new byte[NonceLength];
            nonce[0] = direction;
            for (int i = 0; i < 8; i++)
                nonce[4 + i] = (byte)(counter >> (8 * i));
            var body = Seal(key, nonce, plain, aad);
            var packet = new byte[NonceLength + body.Length];
            Buffer.BlockCopy(nonce, 0, packet, 0, NonceLength);
            Buffer.BlockCopy(body, 0, packet, NonceLength, body.Length);
            return packet;
        }

        public static byte[] DecryptAES(byte[] key, byte[] sealedPacket, byte[] aad)
        {
            if (key == null || key.Length != KeyLength || sealedPacket == null)
                return null;
            if (sealedPacket.Length < NonceLength + TagLength)
                return null;
            var nonce = new byte[NonceLength];
            Buffer.BlockCopy(sealedPacket, 0, nonce, 0, NonceLength);
            int cipherLen = sealedPacket.Length - NonceLength - TagLength;
            var cipher = new byte[cipherLen];
            var tag = new byte[TagLength];
            Buffer.BlockCopy(sealedPacket, NonceLength, cipher, 0, cipherLen);
            Buffer.BlockCopy(sealedPacket, NonceLength + cipherLen, tag, 0, TagLength);
            return Open(key, nonce, cipher, tag, aad ?? Array.Empty<byte>());
        }

        public static byte[] BuildKeyExchange(ushort sequence, byte[] publicKey)
        {
            var packet = new byte[HeaderLength + KeyLength];
            WriteHeader(packet, KeyExchangeType, sequence);
            Buffer.BlockCopy(publicKey, 0, packet, HeaderLength, KeyLength);
            return packet;
        }

        public static byte[] BuildEncrypted(ushort sequence, byte[] key, ulong counter, byte[] plain, byte direction)
        {
            var header = new byte[HeaderLength];
            WriteHeader(header, EncryptedType, sequence);
            var body = EncryptAES(key, counter, plain, header, direction);
            var packet = new byte[HeaderLength + body.Length];
            Buffer.BlockCopy(header, 0, packet, 0, HeaderLength);
            Buffer.BlockCopy(body, 0, packet, HeaderLength, body.Length);
            return packet;
        }

        public static bool TryOpen(byte[] packet, int length, byte[] key, out byte[] plain)
        {
            plain = null;
            if (packet == null || length < HeaderLength || key == null)
                return false;
            if (packet[0] != EncryptedType)
                return false;
            var header = new byte[HeaderLength];
            Buffer.BlockCopy(packet, 0, header, 0, HeaderLength);
            var body = new byte[length - HeaderLength];
            Buffer.BlockCopy(packet, HeaderLength, body, 0, body.Length);
            plain = DecryptAES(key, body, header);
            return plain != null;
        }

        public static bool TryReadHeader(byte[] packet, int length, out byte type, out ushort sequence)
        {
            type = 0;
            sequence = 0;
            if (packet == null || length < HeaderLength)
                return false;
            type = packet[0];
            sequence = (ushort)((packet[1] << 8) | packet[2]);
            return type == KeyExchangeType || type == EncryptedType;
        }

        public static void CheckVectors()
        {
            if (vectorsReady)
                return;
            var zeros = new byte[KeyLength];
            var empty = EncryptAES(zeros, 0, Array.Empty<byte>(), Array.Empty<byte>(), 0);
            const string emptyTag = "530f8afbc74536b9a963b4f1c4cb738b";
            if (empty.Length != NonceLength + TagLength || ToHex(empty, NonceLength, TagLength) != emptyTag)
                throw new InvalidOperationException("Пустой AES-GCM не совпал с контрольным тегом.");

            var plain = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            var aad = new byte[] { 11, 0, 1 };
            var sample = EncryptAES(zeros, 1, plain, aad, ClientToServer);
            const string sampleHex = "010000000100000000000000e431c7a5f705d1597adbb4cf6561bbc3e1b8c272b2e90f0c4690";
            if (ToHex(sample, 0, sample.Length) != sampleHex)
                throw new InvalidOperationException("AES-GCM с нагрузкой не совпал с контрольным вектором.");
            var back = DecryptAES(zeros, sample, aad);
            if (back == null || !FixedEquals(back, 0, plain, 0, plain.Length))
                throw new InvalidOperationException("DecryptAES не вернул исходные байты.");
            sample[sample.Length - 1] ^= 1;
            if (DecryptAES(zeros, sample, aad) != null)
                throw new InvalidOperationException("Подмена байта тега не была отвергнута.");

            var alicePrivate = FromHex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
            var bobPrivate = FromHex("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
            var alicePublic = X25519(alicePrivate, BasePoint);
            var bobPublic = X25519(bobPrivate, BasePoint);
            if (ToHex(alicePublic, 0, 32) != "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a")
                throw new InvalidOperationException("Открытый ключ X25519 Алисы не совпал с RFC 7748.");
            if (ToHex(bobPublic, 0, 32) != "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f")
                throw new InvalidOperationException("Открытый ключ X25519 Боба не совпал с RFC 7748.");
            var aliceKey = new byte[KeyLength];
            var bobKey = new byte[KeyLength];
            if (!DeriveSessionKey(alicePrivate, bobPublic, aliceKey) || !DeriveSessionKey(bobPrivate, alicePublic, bobKey))
                throw new InvalidOperationException("DeriveSessionKey не собрал ключ.");
            if (!FixedEquals(aliceKey, 0, bobKey, 0, KeyLength))
                throw new InvalidOperationException("Две стороны получили разные ключи сессии.");
            if (ToHex(aliceKey, 0, 32) != "7ccaa77ccb6b91b578683758694a48e8e077b3f5b36b40742a5b722ea77d4f69")
                throw new InvalidOperationException("HKDF game-udp-v1 не совпал с контрольным ключом.");

            var one = BuildEncrypted(1, aliceKey, 1, plain, ClientToServer);
            var two = BuildEncrypted(2, aliceKey, 1, plain, ServerToClient);
            if (FixedEquals(one, HeaderLength, two, HeaderLength, NonceLength))
                throw new InvalidOperationException("Nonce клиента и сервера совпали при одном счётчике.");
            if (!TryOpen(one, one.Length, aliceKey, out var opened) || !FixedEquals(opened, 0, plain, 0, plain.Length))
                throw new InvalidOperationException("Пакет ENCRYPTED не открылся своим ключом.");
            one[one.Length - 2] ^= 0x40;
            if (TryOpen(one, one.Length, aliceKey, out _))
                throw new InvalidOperationException("Подмена шифртекста не была отвергнута.");
            vectorsReady = true;
        }

        static byte[] Seal(byte[] key, byte[] nonce, byte[] plain, byte[] aad)
        {
            using (var aes = CreateAes(key))
            {
                var h = new byte[16];
                var zero = new byte[16];
                EncryptBlock(aes, zero, h);
                var j0 = new byte[16];
                Buffer.BlockCopy(nonce, 0, j0, 0, NonceLength);
                j0[15] = 1;
                var tagMask = new byte[16];
                EncryptBlock(aes, j0, tagMask);
                var counter = (byte[])j0.Clone();
                var cipher = new byte[plain.Length];
                var stream = new byte[16];
                for (int offset = 0; offset < plain.Length; offset += 16)
                {
                    Inc32(counter);
                    EncryptBlock(aes, counter, stream);
                    int n = Math.Min(16, plain.Length - offset);
                    for (int i = 0; i < n; i++)
                        cipher[offset + i] = (byte)(plain[offset + i] ^ stream[i]);
                }

                var tag = new byte[16];
                GHash(h, aad, cipher, tag);
                for (int i = 0; i < TagLength; i++)
                    tag[i] ^= tagMask[i];
                var body = new byte[cipher.Length + TagLength];
                Buffer.BlockCopy(cipher, 0, body, 0, cipher.Length);
                Buffer.BlockCopy(tag, 0, body, cipher.Length, TagLength);
                return body;
            }
        }

        static byte[] Open(byte[] key, byte[] nonce, byte[] cipher, byte[] tag, byte[] aad)
        {
            using (var aes = CreateAes(key))
            {
                var h = new byte[16];
                var zero = new byte[16];
                EncryptBlock(aes, zero, h);
                var expect = new byte[16];
                GHash(h, aad, cipher, expect);
                var j0 = new byte[16];
                Buffer.BlockCopy(nonce, 0, j0, 0, NonceLength);
                j0[15] = 1;
                var tagMask = new byte[16];
                EncryptBlock(aes, j0, tagMask);
                for (int i = 0; i < TagLength; i++)
                    expect[i] ^= tagMask[i];
                if (!FixedEquals(expect, 0, tag, 0, TagLength))
                    return null;

                var counter = (byte[])j0.Clone();
                var plain = new byte[cipher.Length];
                var stream = new byte[16];
                for (int offset = 0; offset < cipher.Length; offset += 16)
                {
                    Inc32(counter);
                    EncryptBlock(aes, counter, stream);
                    int n = Math.Min(16, cipher.Length - offset);
                    for (int i = 0; i < n; i++)
                        plain[offset + i] = (byte)(cipher[offset + i] ^ stream[i]);
                }

                return plain;
            }
        }

        static void GHash(byte[] h, byte[] aad, byte[] cipher, byte[] output)
        {
            var y = new byte[16];
            Absorb(h, y, aad);
            Absorb(h, y, cipher);
            var length = new byte[16];
            WriteU64BE(length, 0, (ulong)aad.Length * 8);
            WriteU64BE(length, 8, (ulong)cipher.Length * 8);
            Absorb(h, y, length);
            Buffer.BlockCopy(y, 0, output, 0, 16);
        }

        static void Absorb(byte[] h, byte[] y, byte[] data)
        {
            if (data == null || data.Length == 0)
                return;
            var block = new byte[16];
            var product = new byte[16];
            for (int offset = 0; offset < data.Length; offset += 16)
            {
                Array.Clear(block, 0, 16);
                int n = Math.Min(16, data.Length - offset);
                Buffer.BlockCopy(data, offset, block, 0, n);
                XorBlock(y, block);
                GfMul(y, h, product);
                Buffer.BlockCopy(product, 0, y, 0, 16);
            }
        }

        static void GfMul(byte[] x, byte[] y, byte[] z)
        {
            var v = (byte[])y.Clone();
            Array.Clear(z, 0, 16);
            for (int i = 0; i < 16; i++)
            {
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((x[i] & (1 << (7 - bit))) != 0)
                        XorBlock(z, v);
                    int lsb = v[15] & 1;
                    int carry = 0;
                    for (int k = 0; k < 16; k++)
                    {
                        int next = v[k] & 1;
                        v[k] = (byte)((v[k] >> 1) | (carry << 7));
                        carry = next;
                    }

                    if (lsb != 0)
                        v[0] ^= 0xE1;
                }
            }
        }

        static void Inc32(byte[] counter)
        {
            for (int i = 15; i >= 12; i--)
            {
                counter[i]++;
                if (counter[i] != 0)
                    break;
            }
        }

        static Aes CreateAes(byte[] key)
        {
            var aes = Aes.Create();
            aes.Key = key;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            return aes;
        }

        static void EncryptBlock(Aes aes, byte[] input, byte[] output)
        {
            using (var enc = aes.CreateEncryptor())
            {
                var block = enc.TransformFinalBlock(input, 0, 16);
                Buffer.BlockCopy(block, 0, output, 0, 16);
            }
        }

        static byte[] X25519(byte[] scalar, byte[] coordinate)
        {
            var k = DecodeScalar(scalar);
            var x1 = DecodeCoordinate(coordinate);
            var x2 = BigInteger.One;
            var z2 = BigInteger.Zero;
            var x3 = x1;
            var z3 = BigInteger.One;
            var swap = 0;
            var a24 = new BigInteger(121665);
            for (int t = 254; t >= 0; t--)
            {
                int kt = (int)((k >> t) & BigInteger.One);
                swap ^= kt;
                if (swap != 0)
                {
                    var tx = x2;
                    x2 = x3;
                    x3 = tx;
                    var tz = z2;
                    z2 = z3;
                    z3 = tz;
                }

                swap = kt;
                var a = Mod(x2 + z2);
                var aa = Mod(a * a);
                var b = Mod(x2 - z2);
                var bb = Mod(b * b);
                var e = Mod(aa - bb);
                var c = Mod(x3 + z3);
                var d = Mod(x3 - z3);
                var da = Mod(d * a);
                var cb = Mod(c * b);
                var sum = Mod(da + cb);
                var diff = Mod(da - cb);
                x3 = Mod(sum * sum);
                z3 = Mod(x1 * Mod(diff * diff));
                x2 = Mod(aa * bb);
                z2 = Mod(e * Mod(aa + a24 * e));
            }

            if (swap != 0)
            {
                var tx = x2;
                x2 = x3;
                x3 = tx;
                var tz = z2;
                z2 = z3;
                z3 = tz;
            }

            var result = Mod(x2 * BigInteger.ModPow(z2, Field - 2, Field));
            return Encode(result);
        }

        static BigInteger DecodeScalar(byte[] scalar)
        {
            var copy = (byte[])scalar.Clone();
            copy[0] &= 248;
            copy[31] &= 127;
            copy[31] |= 64;
            return ToUnsigned(copy);
        }

        static BigInteger DecodeCoordinate(byte[] coordinate)
        {
            var copy = (byte[])coordinate.Clone();
            copy[31] &= 127;
            return ToUnsigned(copy);
        }

        static BigInteger ToUnsigned(byte[] little)
        {
            var signed = new byte[33];
            Buffer.BlockCopy(little, 0, signed, 0, 32);
            return new BigInteger(signed);
        }

        static byte[] Encode(BigInteger value)
        {
            var raw = value.ToByteArray();
            var output = new byte[32];
            Buffer.BlockCopy(raw, 0, output, 0, Math.Min(32, raw.Length));
            return output;
        }

        static BigInteger Mod(BigInteger value)
        {
            var remainder = value % Field;
            return remainder.Sign < 0 ? remainder + Field : remainder;
        }

        static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info, int length)
        {
            byte[] prk;
            using (var extract = new HMACSHA256(salt))
                prk = extract.ComputeHash(ikm);
            var okm = new byte[length];
            var previous = Array.Empty<byte>();
            int filled = 0;
            byte counter = 1;
            using (var expand = new HMACSHA256(prk))
            {
                while (filled < length)
                {
                    var input = new byte[previous.Length + info.Length + 1];
                    Buffer.BlockCopy(previous, 0, input, 0, previous.Length);
                    Buffer.BlockCopy(info, 0, input, previous.Length, info.Length);
                    input[input.Length - 1] = counter;
                    previous = expand.ComputeHash(input);
                    int take = Math.Min(previous.Length, length - filled);
                    Buffer.BlockCopy(previous, 0, okm, filled, take);
                    filled += take;
                    counter++;
                }
            }

            return okm;
        }

        static void WriteHeader(byte[] packet, byte type, ushort sequence)
        {
            packet[0] = type;
            packet[1] = (byte)(sequence >> 8);
            packet[2] = (byte)sequence;
        }

        static void WriteU64BE(byte[] target, int offset, ulong value)
        {
            for (int i = 7; i >= 0; i--)
            {
                target[offset + i] = (byte)value;
                value >>= 8;
            }
        }

        static void XorBlock(byte[] left, byte[] right)
        {
            for (int i = 0; i < 16; i++)
                left[i] ^= right[i];
        }

        static bool FixedEquals(byte[] left, int leftOffset, byte[] right, int rightOffset, int count)
        {
            int diff = 0;
            for (int i = 0; i < count; i++)
                diff |= left[leftOffset + i] ^ right[rightOffset + i];
            return diff == 0;
        }

        static byte[] MakeBasePoint()
        {
            var point = new byte[32];
            point[0] = 9;
            return point;
        }

        static byte[] FromHex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }

        static string ToHex(byte[] data, int offset, int count)
        {
            var chars = new char[count * 2];
            const string alphabet = "0123456789abcdef";
            for (int i = 0; i < count; i++)
            {
                chars[i * 2] = alphabet[data[offset + i] >> 4];
                chars[i * 2 + 1] = alphabet[data[offset + i] & 15];
            }

            return new string(chars);
        }
    }
}
