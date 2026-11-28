using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using TACTLib.Client;
using TACTLib.Helpers;

namespace TACTLib.Core.Product.Tank {
    public class ContentManifestFile {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct HashData : IComparable<HashData> { // version 24+
            public ulong GUID;
            public uint Size;
            public byte Unknown;
            public CKey ContentKey;

            public int CompareTo(HashData other) {
                return GUID.CompareTo(other.GUID);
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct HashData23 { // up to version 23
            public ulong GUID;
            public uint Size;
            public CKey ContentKey;

            public HashData ToHashData() {
                return new HashData() {
                    GUID = GUID,
                    Size = Size,
                    Unknown = 0,
                    ContentKey = ContentKey
                };
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct CMFHeader22 { // up to 1.29
            public uint m_buildVersionRaw;
            public uint m_unk04;
            public uint m_unk08;
            public uint m_unk0C;
            public uint m_unk10;
            public int m_dataCount;
            public uint m_unk1C;
            public int m_entryCount;
            public uint m_magic;
        
            public CMFHeader Upgrade() {
                return new CMFHeader {
                    // todo: why did they start shifting in 1.28
                    // no builds are higher than 65535 in this range, so use that as the heuristic
                    m_buildVersion = m_buildVersionRaw > ushort.MaxValue ? 
                        m_buildVersionRaw >> 8 : 
                        m_buildVersionRaw,
                    m_dataCount = m_dataCount,
                    m_entryCount = m_entryCount,
                    m_magic = m_magic
                };
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct CMFHeader23 { // 1.30+
            public uint m_buildVersion;
            public uint m_unk04;
            public uint m_unk08;
            public uint m_unk0C;
            public uint m_unk10;
            public uint m_unk14;
            public int m_dataCount;
            public uint m_unk1C;
            public int m_entryCount;
            public uint m_magic;

            public CMFHeader Upgrade() {
                return new CMFHeader {
                    m_buildVersion = m_buildVersion,
                    m_dataCount = m_dataCount,
                    m_entryCount = m_entryCount,
                    m_magic = m_magic
                };
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct CMFHeader { // 1.48+, version 26
            public uint m_buildVersion;
            public uint m_unk04;
            public uint m_unk08;
            public uint m_unk0C;
            public uint m_unk10;
            public uint m_unk14;
            public uint m_unk18;
            public int m_dataPatchRecordCount;
            public int m_dataCount;
            public int m_entryPatchRecordCount;
            public int m_entryCount;
            public uint m_magic;
        
            public const uint UNENCRYPTED_MAGIC = 0x666D63;
            public const int ENCRYPTED_MAGIC = 0x636D66;

            public uint GetNonEncryptedMagic() {
                if (!IsEncrypted()) return m_magic;
                return BinaryPrimitives.ReverseEndianness(m_magic);
            }

            public byte GetVersion() {
                return (byte)(GetNonEncryptedMagic() >> 24);
            }

            public bool IsEncrypted() {
                // important to keep as equality, rather than inequality
                // it's "is encrypted cmf" - APM format is using same header with different magic
                return (m_magic >> 8) == ENCRYPTED_MAGIC;
            }
        }

        public string m_name;
        public CMFHeader m_header;

        public AssetPackageManifest.Entry[] m_entries = null!;
        public HashData[] m_hashList = null!;

        private static bool TryReadHeader(Stream stream, Func<Stream, CMFHeader> readHeader, byte minVersion, uint expectedMagic, out CMFHeader header)
        {
            stream.Position = 0;
            header = readHeader(stream);

            var magic = header.GetNonEncryptedMagic() & 0xFFFFFF;
            if (magic != expectedMagic)
            {
                // footer magic isn't in the right place, we can't check the version
                return false;
            }

            var version = header.GetVersion();
            if (version == 0)
            {
                // sanity check
                return false;
            }
            if (version < minVersion)
            {
                // in case the structures happen to have the same offsets
                return false;
            }

            return true;
        }

        public static CMFHeader ReadHeader(Stream stream, uint expectedMagic=CMFHeader.UNENCRYPTED_MAGIC)
        {
            // todo: same todos as ReadHeader in ResourceGraph
            
            CMFHeader header;
            if (!TryReadHeader(stream, static stream => stream.Read<CMFHeader>(), 26, expectedMagic, out header) &&
                !TryReadHeader(stream, static stream => stream.Read<CMFHeader23>().Upgrade(), 23, expectedMagic, out header) &&
                !TryReadHeader(stream, static stream => stream.Read<CMFHeader22>().Upgrade(), 22, expectedMagic, out header))
            {
                // whatever, just try
                stream.Position = 0;
                header = stream.Read<CMFHeader>();
                
                Logger.Error(nameof(ContentManifestFile), $"CMF header not recognised - 0x{header.m_magic:X8}");
            }

            return header;
        }

        public ContentManifestFile(ClientHandler client, Stream stream, string name) {
            m_name = name;
            using (BinaryReader reader = new BinaryReader(stream)) {
                m_header = ReadHeader(stream);

                if (m_header.IsEncrypted()) {
                    using (var decryptedReader = ManifestCryptoHandler.GetDecryptedReader(name, "CMF", m_header, m_header.m_buildVersion, client.Product, stream))
                        ParseEntries(decryptedReader);
                } else {
                    ParseEntries(reader);
                }
            }
        }

        private void ParseEntries(BinaryReader reader) {
            m_entries = reader.ReadArray<AssetPackageManifest.Entry>(m_header.m_entryCount);
            if (m_header.GetVersion() >= 24) { // 1.35+
                m_hashList = reader.ReadArray<HashData>(m_header.m_dataCount);
            } else {
                m_hashList = reader.ReadArray<HashData23>(m_header.m_dataCount).Select(x => x.ToHashData()).ToArray();
            }

            if (m_entries.Length >= 1 && m_entries[0].m_index != 1) {
                Logger.Warn("CMF", "CMF Crypto using invalid IV. This can probably be ignored.");
            }
        }

        public bool TryGet(ulong guid, out HashData hashData) {
            var speculativeEntry = new HashData {
                GUID = guid
            };

            var index = Array.BinarySearch(m_hashList, speculativeEntry);
            if (index < 0 || index >= m_hashList.Length) {
                hashData = default;
                return false;
            }

            hashData = m_hashList[index];
            return true;
        }

        public bool Exists(ulong guid) {
            return TryGet(guid, out _);
        }

        public HashData GetHashData(ulong guid) {
            if (TryGet(guid, out var data)) {
                return data;
            }

            throw new FileNotFoundException($"{guid:X16}");
        }

        public Stream? OpenFile(ClientHandler client, ulong guid) {
            var data = GetHashData(guid);
            return client.OpenCKey(data.ContentKey);
        }
    }
}