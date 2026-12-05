using System;
using System.Buffers.Binary;
using System.IO;

namespace DesktopAICompanion.PetStudioModule
{
    // ZipArchive materializes the entire central directory on its first Entries access. Read the
    // bounded envelope and verify its actual record boundaries on the same handle before that point.
    internal static class SkinZipDirectory
    {
        private const uint EndSignature = 0x06054b50;
        private const uint Zip64LocatorSignature = 0x07064b50;
        private const uint Zip64EndSignature = 0x06064b50;
        private const uint FileHeaderSignature = 0x02014b50;
        private const uint DigitalSignature = 0x05054b50;

        internal static void Check(Stream file, int maximumEntries, int maximumDirectoryBytes)
        {
            const int endSize = 22;
            int tailLength = (int)Math.Min(file.Length, endSize + ushort.MaxValue);
            var tail = new byte[tailLength];
            long tailStart = file.Length - tail.Length;
            file.Position = tailStart;
            file.ReadExactly(tail);
            int end = tail.Length - sizeof(uint);
            while (end >= 0 && U32(tail, end) != EndSignature) end--;
            // Reject an ambiguous/trailing footer instead of letting the ZIP reader select a different one.
            if (end < 0) throw new InvalidDataException("The skin ZIP has no end-of-central-directory record.");
            if (tail.Length - end < endSize) throw BadEndComment();
            ushort commentBytes = U16(tail, end + 20);
            int remainingBytes = tail.Length - end - endSize;
            CheckCommentLength(commentBytes, remainingBytes);

            int disk = U16(tail, end + 4), directoryDisk = U16(tail, end + 6);
            int entriesOnDisk = U16(tail, end + 8), entries = U16(tail, end + 10);
            long directoryBytes = U32(tail, end + 12), directoryStart = U32(tail, end + 16);
            long directoryEnd = tailStart + end;
            long entryCount = entries;
            long locatorStart = directoryEnd - 20;
            Span<byte> locator = stackalloc byte[20];
            if (locatorStart >= 0)
            {
                file.Position = locatorStart;
                file.ReadExactly(locator);
            }
            bool hasZip64 = locatorStart >= 0 && U32(locator, 0) == Zip64LocatorSignature;
            if (hasZip64)
            {
                long zip64Start = I64(locator, 8);
                if (U32(locator, 4) != 0 || U32(locator, 16) != 1) throw SplitArchive();
                if (zip64Start < 0 || zip64Start > locatorStart - 56) throw BadDirectory();
                file.Position = zip64Start;
                Span<byte> zip64 = stackalloc byte[56];
                file.ReadExactly(zip64);
                long recordBytes = I64(zip64, 4);
                if (U32(zip64, 0) != Zip64EndSignature || recordBytes != locatorStart - zip64Start - 12)
                    throw BadDirectory();
                if (recordBytes - 44 > maximumDirectoryBytes) throw MetadataLimit(maximumDirectoryBytes);
                if (U32(zip64, 16) != 0 || U32(zip64, 20) != 0 || I64(zip64, 24) != I64(zip64, 32))
                    throw SplitArchive();
                entryCount = I64(zip64, 32);
                long fullSize = I64(zip64, 40), fullStart = I64(zip64, 48);
                CheckZip64Fields((entries, entriesOnDisk, directoryBytes, directoryStart), (entryCount, fullSize, fullStart));
                directoryBytes = fullSize;
                directoryStart = fullStart;
                directoryEnd = zip64Start;
            }
            if ((disk != 0 && !(hasZip64 && disk == ushort.MaxValue)) ||
                (directoryDisk != 0 && !(hasZip64 && directoryDisk == ushort.MaxValue)) ||
                (!hasZip64 && entriesOnDisk != entries)) throw SplitArchive();
            CheckDirectoryLayout(hasZip64, entryCount, directoryStart, directoryBytes, directoryEnd);
            if (entryCount > maximumEntries)
                throw new IOException("This skin archive contains more than " + maximumEntries + " entries.");
            // The layout check makes the declared size equal the physical span. Reject before seeking
            // to the directory. CheckRecords also bounds its own scan.
            if (directoryBytes > maximumDirectoryBytes) throw MetadataLimit(maximumDirectoryBytes);

            file.Position = directoryStart;
            CheckRecords(file, directoryEnd, entryCount, maximumDirectoryBytes);
            file.Position = 0;
        }

        internal static void CheckCommentLength(ushort declaredBytes, int availableBytes)
        {
            if (declaredBytes != availableBytes) throw BadEndComment();
        }

        // ZIP64 permits sentinel values in the classic end record. Every other field must match.
        internal static void CheckZip64Fields((int Entries, int OnDisk, long Bytes, long Start) classic,
            (long Entries, long Bytes, long Start) zip64)
        {
            if ((classic.Entries != ushort.MaxValue && classic.Entries != zip64.Entries) ||
                (classic.OnDisk != ushort.MaxValue && classic.OnDisk != zip64.Entries) ||
                (classic.Bytes != uint.MaxValue && classic.Bytes != zip64.Bytes) ||
                (classic.Start != uint.MaxValue && classic.Start != zip64.Start)) throw BadDirectory();
        }

        internal static void CheckDirectoryLayout(bool hasZip64, long entryCount, long directoryStart,
            long directoryBytes, long directoryEnd)
        {
            if (!hasZip64 && (directoryStart == uint.MaxValue || directoryBytes == uint.MaxValue))
                throw new InvalidDataException("The skin ZIP uses ZIP64 directory offsets without a ZIP64 locator.");
            if (entryCount < 0 || directoryStart < 0 || directoryBytes < 0) throw BadDirectory();
            if (directoryStart > directoryEnd || directoryBytes != directoryEnd - directoryStart)
                throw new InvalidDataException("The ZIP directory offsets do not match this file. Save the skin as a standalone ZIP.");
        }

        // Read only the fixed header of each declared entry. The three variable fields must fit
        // exactly in the surveyed range, apart from the ZIP format's optional digital signature.
        internal static void CheckRecords(Stream file, long directoryEnd, long entryCount, int maximumDirectoryBytes)
        {
            // Bound the bytes this reader will survey, using its actual start and the applicable end record.
            if (directoryEnd - file.Position > maximumDirectoryBytes) throw MetadataLimit(maximumDirectoryBytes);
            Span<byte> header = stackalloc byte[46];
            for (long i = 0; i < entryCount; i++)
            {
                if (directoryEnd - file.Position < header.Length) throw BadDirectory();
                file.ReadExactly(header);
                if (U32(header, 0) != FileHeaderSignature) throw BadDirectory();
                int skip = U16(header, 28) + U16(header, 30) + U16(header, 32);
                if (skip > directoryEnd - file.Position) throw BadDirectory();
                file.Position += skip;
            }
            if (file.Position != directoryEnd)
            {
                Span<byte> signature = stackalloc byte[6];
                if (directoryEnd - file.Position < signature.Length) throw BadDirectory();
                file.ReadExactly(signature);
                if (U32(signature, 0) != DigitalSignature || U16(signature, 4) != directoryEnd - file.Position)
                    throw BadDirectory();
            }
        }

        private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset));
        private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset));
        private static long I64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset));
        private static InvalidDataException BadEndComment() => new InvalidDataException("Studio cannot import a ZIP with trailing data or an ambiguous end marker in its comment.");
        private static InvalidDataException BadDirectory() => new InvalidDataException("The skin ZIP has inconsistent central-directory metadata.");
        private static InvalidDataException SplitArchive() => new InvalidDataException("Studio cannot import a split ZIP archive.");
        private static IOException MetadataLimit(int bytes) => new IOException("The skin ZIP exceeds the central-directory metadata limit of " + bytes + " bytes.");
    }
}
