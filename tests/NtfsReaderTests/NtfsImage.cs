using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Filesystem.Ntfs;
using System.Text;

namespace NtfsReaderTests
{
	/// <summary>
	/// Builds a minimal NTFS image (boot sector + MFT) in a temp file, so the parser can be
	/// tested end to end without administrator rights or a real volume.
	/// </summary>
	internal sealed class NtfsImage
	{
		private const int RecordSize = 1024;
		private const int ClusterSize = 4096;
		private const int MftCluster = 4;

		public const uint Root = 5;

		private readonly byte[][] _records;

		/// <summary>Cut this many bytes off the end of the image, so that reading the MFT fails halfway.</summary>
		public int MissingBytes { get; set; }

		/// <param name="initializedRecords">Number of MFT records in use, anything after them is old data. Default is all.</param>
		public NtfsImage(int recordCount = 64, int initializedRecords = 0)
		{
			_records = new byte[recordCount][];
			var data = NonResident(0x80, "", (ulong)(recordCount * RecordSize), 0, MftCluster, recordCount * RecordSize / ClusterSize);
			if (initializedRecords > 0)
				Put(data, 56, (ulong)(initializedRecords * RecordSize));
			Add(0, false, FileName("$MFT", Root), data);
			Add(Root, true, FileName(".", Root));
		}

		public void Add(uint index, bool directory, params byte[][] attributes)
		{
			Write(index, directory, 0, 0, attributes);
		}

		/// <summary>Add a record holding attributes which overflowed from another record.</summary>
		public void AddExtension(uint index, uint baseIndex, params byte[][] attributes)
		{
			Write(index, false, baseIndex, 1, attributes);
		}

		public void AddStaleExtension(uint index, uint baseIndex, params byte[][] attributes)
		{
			Write(index, false, baseIndex, 99, attributes);
		}

		private void Write(uint index, bool directory, uint baseIndex, ushort baseSequence, byte[][] attributes)
		{
			var b = new byte[RecordSize];
			Put(b, 0, 0x454c4946u);                       // FILE
			Put(b, 4, (ushort)48);                        // update sequence array offset
			Put(b, 6, (ushort)3);                         // update sequence array count
			Put(b, 16, (ushort)1);                        // sequence number
			Put(b, 20, (ushort)56);                       // first attribute
			Put(b, 22, (ushort)(directory ? 3 : 1));      // in use, directory
			Put(b, 32, baseIndex);
			Put(b, 38, baseSequence);

			int position = 56;
			foreach (var attribute in attributes)
			{
				attribute.CopyTo(b, position);
				position += attribute.Length;
			}
			Put(b, position, 0xFFFFFFFFu);
			Put(b, 24, (uint)(position + 8));

			// protect the last word of each sector, as NTFS does
			Put(b, 48, (ushort)0x1234);
			for (int sector = 0; sector < 2; sector++)
			{
				int last = (sector + 1) * 512 - 2;
				b[50 + sector * 2] = b[last];
				b[51 + sector * 2] = b[last + 1];
				Put(b, last, (ushort)0x1234);
			}
			_records[index] = b;
		}

		/// <summary>Make the end of the record's first sector invalid, as after an incomplete write.</summary>
		public void Damage(uint index)
		{
			_records[index][510] ^= 0xFF;
		}

		public NtfsReader Read(RetrieveMode mode = RetrieveMode.All)
		{
			var image = new byte[MftCluster * ClusterSize + _records.Length * RecordSize];
			Encoding.ASCII.GetBytes("NTFS    ").CopyTo(image, 3);
			Put(image, 11, (ushort)512);
			image[13] = 8;
			Put(image, 40, (ulong)(image.Length / 512));
			Put(image, 48, (ulong)MftCluster);
			image[64] = 0xF6;                             // 1024 byte records
			for (int i = 0; i < _records.Length; i++)
				if (_records[i] != null)
					_records[i].CopyTo(image, MftCluster * ClusterSize + i * RecordSize);

			string path = Path.GetTempFileName();
			try
			{
				Array.Resize(ref image, image.Length - MissingBytes);
				File.WriteAllBytes(path, image);
				using (var stream = File.OpenRead(path))
					return new NtfsReader(stream.SafeFileHandle, new DriveInfo("C:\\"), mode);
			}
			finally
			{
				File.Delete(path);
			}
		}

		public static byte[] FileName(string name, uint parent, byte type = 3)
		{
			var value = new byte[66 + name.Length * 2];
			Put(value, 0, parent);
			value[64] = (byte)name.Length;
			value[65] = type;
			Encoding.Unicode.GetBytes(name).CopyTo(value, 66);
			return Resident(0x30, "", value);
		}

		public static byte[] Dates(DateTime created, DateTime changed, DateTime accessed)
		{
			var value = new byte[72];
			Put(value, 0, (ulong)created.ToFileTimeUtc());
			Put(value, 8, (ulong)changed.ToFileTimeUtc());
			Put(value, 24, (ulong)accessed.ToFileTimeUtc());
			return Resident(0x10, "", value);
		}

		public static byte[] Resident(uint type, string name, byte[] value)
		{
			int valueOffset = Align(24 + name.Length * 2);
			var b = Header(type, name, 24, Align(valueOffset + value.Length));
			Put(b, 16, (uint)value.Length);
			Put(b, 20, (ushort)valueOffset);
			value.CopyTo(b, valueOffset);
			return b;
		}

		public static byte[] NonResident(uint type, string name, ulong size, ulong startVcn = 0, ushort cluster = 100, int clusters = 1)
		{
			int runOffset = Align(64 + name.Length * 2);
			var b = Header(type, name, 64, runOffset + 8);
			b[8] = 1;
			Put(b, 16, startVcn);
			Put(b, 24, startVcn + (ulong)clusters - 1);
			Put(b, 32, (ushort)runOffset);
			if (startVcn == 0)                            // sizes only exist in the first extent
			{
				Put(b, 40, size);
				Put(b, 48, size);
				Put(b, 56, size);
			}
			b[runOffset] = 0x22;                          // 2 byte length, 2 byte offset
			Put(b, runOffset + 1, (ushort)clusters);
			Put(b, runOffset + 3, cluster);
			return b;
		}

		private static byte[] Header(uint type, string name, int nameOffset, int length)
		{
			var b = new byte[length];
			Put(b, 0, type);
			Put(b, 4, (uint)length);
			b[9] = (byte)name.Length;
			Put(b, 10, (ushort)nameOffset);
			Encoding.Unicode.GetBytes(name).CopyTo(b, nameOffset);
			return b;
		}

		private static int Align(int value) { return (value + 7) & ~7; }
		private static void Put(byte[] b, int offset, ushort value) { BitConverter.GetBytes(value).CopyTo(b, offset); }
		private static void Put(byte[] b, int offset, uint value) { BitConverter.GetBytes(value).CopyTo(b, offset); }
		private static void Put(byte[] b, int offset, ulong value) { BitConverter.GetBytes(value).CopyTo(b, offset); }
	}
}
