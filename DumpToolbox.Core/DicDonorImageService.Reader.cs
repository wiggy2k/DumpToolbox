using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core;

public sealed partial class DicDonorImageService
{
    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }

    private sealed record DonorFilesystem(
        byte[]? Pvd,
        string VolumeIdentifier,
        bool HasJoliet,
        IReadOnlyList<DicDonorFile> Files,
        IReadOnlyList<DicDonorFile> JolietFiles,
        HashSet<long> MetadataLbas,
        NeroNriDetector.SystemAreaRecord? NeroSystemAreaRecord,
        IReadOnlyList<NeroNriPayloadRequirement> NeroProjectRequirements);

    private sealed class DonorImageReader : IAsyncDisposable
    {
        private readonly FileStream _stream;
        private readonly long _extentLbaOrigin;
        public int SectorSize { get; }
        public bool HasExactRawSectors { get; }
        public IReadOnlyList<string> SourceWarnings { get; }
        public long SectorCount => _stream.Length / SectorSize;

        private DonorImageReader(FileStream stream, int sectorSize, PreparedSourceDiscImage prepared, long extentLbaOrigin = 0)
        {
            _stream = stream;
            SectorSize = sectorSize;
            HasExactRawSectors = sectorSize == RawSectorSize && prepared.ExactRawSectors;
            _extentLbaOrigin = extentLbaOrigin;
            SourceWarnings = extentLbaOrigin > 0
                ? prepared.Warnings.Concat([$"Raw data-track addresses prove an absolute ISO9660 extent origin at LBA {extentLbaOrigin:N0}; file reads are mapped into this track file."]).ToArray()
                : prepared.Warnings;
        }

        public static async Task<DonorImageReader> OpenAsync(string path, CancellationToken cancellationToken)
        {
            var prepared = await SourceDiscImagePreparation.PrepareAsync(path, cancellationToken).ConfigureAwait(false);
            var stream = new FileStream(
                prepared.Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4 * 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.RandomAccess);

            try
            {
                if (stream.Length % CookedSectorSize == 0 &&
                    await HasCd001AtAsync(stream, CookedSectorSize, cancellationToken).ConfigureAwait(false))
                    return new DonorImageReader(stream, CookedSectorSize, prepared);

                if (stream.Length % RawSectorSize == 0 &&
                    await HasCd001AtAsync(stream, RawSectorSize, cancellationToken).ConfigureAwait(false))
                    return new DonorImageReader(stream, RawSectorSize, prepared,
                        await DetectExtentOriginAsync(stream, cancellationToken).ConfigureAwait(false));

                throw new InvalidOperationException("Could not identify the donor as a 2048-byte ISO or 2352-byte raw BIN containing an ISO9660 PVD at LBA 16.");
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static async Task<long> DetectExtentOriginAsync(FileStream stream, CancellationToken token)
        {
            static long Address(byte[] raw)
            {
                if (raw[0] != 0 || raw[11] != 0 || raw.AsSpan(1, 10).ContainsAnyExcept((byte)255) || raw[15] is not (1 or 2)) return -1;
                static int Bcd(byte b) => (b >> 4) > 9 || (b & 15) > 9 ? -1 : (b >> 4) * 10 + (b & 15);
                int m = Bcd(raw[12]), s = Bcd(raw[13]), f = Bcd(raw[14]);
                return m < 0 || s is < 0 or >= 60 || f is < 0 or >= 75 ? -1 : (m * 60L + s) * 75 + f - 150;
            }
            var first = new byte[RawSectorSize]; stream.Position = 0; await ReadExactlyAsync(stream, first, token).ConfigureAwait(false);
            long origin = Address(first); if (origin <= 0) return 0;
            var pvd = new byte[RawSectorSize]; stream.Position = 16L * RawSectorSize; await ReadExactlyAsync(stream, pvd, token).ConfigureAwait(false);
            if (Address(pvd) != origin + 16) return 0;
            int user = pvd[15] == 1 ? 16 : 24;
            uint root = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(user + 158));
            if (pvd[user] != 1 || root != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(user + 162)) ||
                root < origin || root - origin >= stream.Length / RawSectorSize) return 0;
            return origin;
        }

        private long PhysicalLba(long lba) => _extentLbaOrigin > 0 && lba >= _extentLbaOrigin ? lba - _extentLbaOrigin : lba;
        public bool CanReadLba(long lba) => PhysicalLba(lba) >= 0 && PhysicalLba(lba) < SectorCount;

        private static async Task<bool> HasCd001AtAsync(FileStream stream, int sectorSize, CancellationToken cancellationToken)
        {
            try
            {
                if (stream.Length < (SystemAreaSectors + 1L) * sectorSize)
                    return false;
                if (sectorSize == CookedSectorSize)
                {
                    byte[] sector = new byte[CookedSectorSize];
                    stream.Position = SystemAreaSectors * (long)sectorSize;
                    await ReadExactlyAsync(stream, sector, cancellationToken).ConfigureAwait(false);
                    return sector.AsSpan(1, 5).SequenceEqual(Cd001);
                }

                byte[] raw = new byte[RawSectorSize];
                stream.Position = SystemAreaSectors * (long)sectorSize;
                await ReadExactlyAsync(stream, raw, cancellationToken).ConfigureAwait(false);
                byte logicalMode = (byte)(raw[15] & 0x03);
                int offset = logicalMode == 1 ? 16 : logicalMode == 2 && (raw[18] & 0x20) == 0 ? 24 : -1;
                return offset >= 0 && raw.AsSpan(offset + 1, 5).SequenceEqual(Cd001);
            }
            catch
            {
                return false;
            }
        }

        public async Task<byte[]> ReadForm1SectorAsync(long lba, CancellationToken cancellationToken, bool trackRelative = false)
        {
            if (!trackRelative) lba = PhysicalLba(lba);
            if (lba < 0 || lba >= SectorCount)
                throw new EndOfStreamException($"LBA {lba} is outside donor image.");

            if (SectorSize == CookedSectorSize)
            {
                byte[] cooked = new byte[CookedSectorSize];
                _stream.Position = lba * CookedSectorSize;
                await ReadExactlyAsync(_stream, cooked, cancellationToken).ConfigureAwait(false);
                return cooked;
            }

            byte[] raw = new byte[RawSectorSize];
            _stream.Position = lba * RawSectorSize;
            await ReadExactlyAsync(_stream, raw, cancellationToken).ConfigureAwait(false);
            byte logicalMode = (byte)(raw[15] & 0x03);
            if (logicalMode == 1)
                return raw.AsSpan(16, CookedSectorSize).ToArray();
            if (logicalMode == 2 && (raw[18] & 0x20) == 0)
                return raw.AsSpan(24, CookedSectorSize).ToArray();
            throw new InvalidOperationException($"Donor LBA {lba:N0} is Mode 2 Form 2 and cannot be represented as a 2048-byte ISO sector.");
        }

        public async Task<byte[]> ReadRawSectorAsync(long lba, CancellationToken cancellationToken)
        {
            lba = PhysicalLba(lba);
            if (SectorSize != RawSectorSize)
                throw new InvalidOperationException("Raw-sector reads require a 2352-byte BIN donor.");
            if (lba < 0 || lba >= SectorCount)
                throw new EndOfStreamException($"LBA {lba} is outside donor image.");

            byte[] raw = new byte[RawSectorSize];
            _stream.Position = lba * RawSectorSize;
            await ReadExactlyAsync(_stream, raw, cancellationToken).ConfigureAwait(false);
            return raw;
        }

        public async Task<byte[]> ReadPayloadSectorAsync(long lba, CancellationToken cancellationToken)
        {
            lba = PhysicalLba(lba);
            if (lba < 0 || lba >= SectorCount)
                throw new EndOfStreamException($"LBA {lba} is outside donor image.");

            if (SectorSize == CookedSectorSize)
                return await ReadForm1SectorAsync(lba, cancellationToken).ConfigureAwait(false);

            byte[] raw = new byte[RawSectorSize];
            _stream.Position = lba * RawSectorSize;
            await ReadExactlyAsync(_stream, raw, cancellationToken).ConfigureAwait(false);
            byte logicalMode = (byte)(raw[15] & 0x03);
            if (logicalMode == 1)
                return raw.AsSpan(16, CookedSectorSize).ToArray();
            if (logicalMode == 2)
                return (raw[18] & 0x20) != 0
                    ? raw.AsSpan(24, 2324).ToArray()
                    : raw.AsSpan(24, CookedSectorSize).ToArray();
            throw new InvalidOperationException($"Unsupported raw donor sector mode at LBA {lba:N0}.");
        }

        public ValueTask DisposeAsync() => _stream.DisposeAsync();
    }
}
