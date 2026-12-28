/*
	The NtfsReader library.

	Copyright (C) 2008 Danny Couture

	This library is free software; you can redistribute it and/or
	modify it under the terms of the GNU Lesser General Public
	License as published by the Free Software Foundation; either
	version 2.1 of the License, or (at your option) any later version.

	This library is distributed in the hope that it will be useful,
	but WITHOUT ANY WARRANTY; without even the implied warranty of
	MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
	Lesser General Public License for more details.

	You should have received a copy of the GNU Lesser General Public
	License along with this library; if not, write to the Free Software
	Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301  USA
  
	For the full text of the license see the "License.txt" file.

	This library is based on the work of Jeroen Kessels, Author of JkDefrag.
	http://www.kessels.com/Jkdefrag/
	
	Special thanks goes to him.
  
	Danny Couture
	Software Architect
*/
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;

namespace System.IO.Filesystem.Ntfs
{
	public sealed partial class NtfsReader : IDisposable
	{
		#region Ntfs Structures

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private unsafe struct BootSector
		{
			fixed byte AlignmentOrReserved1[3];
			public UInt64 Signature;
			public UInt16 BytesPerSector;
			public byte SectorsPerCluster;
			fixed byte AlignmentOrReserved2[26];
			public UInt64 TotalSectors;
			public UInt64 MftStartLcn;
			public UInt64 Mft2StartLcn;
			public UInt32 ClustersPerMftRecord;
			public UInt32 ClustersPerIndexRecord;
		}

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct VolumeData
		{
			public UInt64 VolumeSerialNumber;
			public UInt64 NumberSectors;
			public UInt64 TotalClusters;
			public UInt64 FreeClusters;
			public UInt64 TotalReserved;
			public UInt32 BytesPerSector;
			public UInt32 BytesPerCluster;
			public UInt32 BytesPerFileRecordSegment;
			public UInt32 ClustersPerFileRecordSegment;
			public UInt64 MftValidDataLength;
			public UInt64 MftStartLcn;
			public UInt64 Mft2StartLcn;
			public UInt64 MftZoneStart;
			public UInt64 MftZoneEnd;
		}

		private enum RecordType : uint
		{
			File = 0x454c4946,  //'FILE' in ASCII
		}

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct RecordHeader
		{
			public RecordType Type;                  /* File type, for example 'FILE' */
			public UInt16 UsaOffset;             /* Offset to the Update Sequence Array */
			public UInt16 UsaCount;              /* Size in words of Update Sequence Array */
			public UInt64 Lsn;                   /* $LogFile Sequence Number (LSN) */
		}

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct INodeReference
		{
			public UInt32 InodeNumberLowPart;
			public UInt16 InodeNumberHighPart;
			public UInt16 SequenceNumber;
		};

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct FileRecordHeader
		{
			public RecordHeader RecordHeader;
			public UInt16 SequenceNumber;        /* Sequence number */
			public UInt16 LinkCount;             /* Hard link count */
			public UInt16 AttributeOffset;       /* Offset to the first Attribute */
			public UInt16 Flags;                 /* Flags. bit 1 = in use, bit 2 = directory, bit 4 & 8 = unknown. */
			public UInt32 BytesInUse;             /* Real size of the FILE record */
			public UInt32 BytesAllocated;         /* Allocated size of the FILE record */
			public INodeReference BaseFileRecord;     /* File reference to the base FILE record */
			public UInt16 NextAttributeNumber;   /* Next Attribute Id */
			public UInt16 Padding;               /* Align to 4 UCHAR boundary (XP) */
			public UInt32 MFTRecordNumber;        /* Number of this MFT Record (XP) */
			public UInt16 UpdateSeqNum;          /*  */
		};

		private enum AttributeType : uint
		{
			AttributeInvalid = 0x00,         /* Not defined by Windows */
			AttributeStandardInformation = 0x10,
			AttributeAttributeList = 0x20,
			AttributeFileName = 0x30,
			AttributeObjectId = 0x40,
			AttributeSecurityDescriptor = 0x50,
			AttributeVolumeName = 0x60,
			AttributeVolumeInformation = 0x70,
			AttributeData = 0x80,
			AttributeIndexRoot = 0x90,
			AttributeIndexAllocation = 0xA0,
			AttributeBitmap = 0xB0,
			AttributeReparsePoint = 0xC0,         /* Reparse Point = Symbolic link */
			AttributeEAInformation = 0xD0,
			AttributeEA = 0xE0,
			AttributePropertySet = 0xF0,
			AttributeLoggedUtilityStream = 0x100
		};

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct Attribute
		{
			public AttributeType AttributeType;
			public UInt32 Length;
			public byte Nonresident;
			public byte NameLength;
			public UInt16 NameOffset;
			public UInt16 Flags;              /* 0x0001 = Compressed, 0x4000 = Encrypted, 0x8000 = Sparse */
			public UInt16 AttributeNumber;
		}

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private unsafe struct AttributeList
		{
			public AttributeType AttributeType;
			public UInt16 Length;
			public byte NameLength;
			public byte NameOffset;
			public UInt64 LowestVcn;
			public INodeReference FileReferenceNumber;
			public UInt16 Instance;
			public fixed UInt16 AlignmentOrReserved[3];
		};

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct AttributeFileName
		{
			public INodeReference ParentDirectory;
			public UInt64 CreationTime;
			public UInt64 ChangeTime;
			public UInt64 LastWriteTime;
			public UInt64 LastAccessTime;
			public UInt64 AllocatedSize;
			public UInt64 DataSize;
			public UInt32 FileAttributes;
			public UInt32 AlignmentOrReserved;
			public byte NameLength;
			public byte NameType;                 /* NTFS=0x01, DOS=0x02 */
			public char Name;
		};

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct AttributeStandardInformation
		{
			public UInt64 CreationTime;
			public UInt64 FileChangeTime;
			public UInt64 MftChangeTime;
			public UInt64 LastAccessTime;
			public UInt32 FileAttributes;       /* READ_ONLY=0x01, HIDDEN=0x02, SYSTEM=0x04, VOLUME_ID=0x08, ARCHIVE=0x20, DEVICE=0x40 */
			public UInt32 MaximumVersions;
			public UInt32 VersionNumber;
			public UInt32 ClassId;
			public UInt32 OwnerId;                        // NTFS 3.0 only
			public UInt32 SecurityId;                     // NTFS 3.0 only
			public UInt64 QuotaCharge;                // NTFS 3.0 only
			public UInt64 Usn;                              // NTFS 3.0 only
		};

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct ResidentAttribute
		{
			public Attribute Attribute;
			public UInt32 ValueLength;
			public UInt16 ValueOffset;
			public UInt16 Flags;               // 0x0001 = Indexed
		};

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private unsafe struct NonResidentAttribute
		{
			public Attribute Attribute;
			public UInt64 StartingVcn;
			public UInt64 LastVcn;
			public UInt16 RunArrayOffset;
			public byte CompressionUnit;
			public fixed byte AlignmentOrReserved[5];
			public UInt64 AllocatedSize;
			public UInt64 DataSize;
			public UInt64 InitializedSize;
			public UInt64 CompressedSize;    // Only when compressed
		};

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct Fragment
		{
			public UInt64 Lcn;                // Logical cluster number, location on disk.
			public UInt64 NextVcn;            // Virtual cluster number of next fragment.

			public Fragment(UInt64 lcn, UInt64 nextVcn)
			{
				Lcn = lcn;
				NextVcn = nextVcn;
			}
		}

		#endregion

		#region Private Classes

		private sealed class Stream
		{
			public UInt64 Clusters;                      // Total number of clusters.
			public UInt64 Size;                          // Total number of bytes.
			public AttributeType Type;
			public int NameIndex;
			public List<Fragment> _fragments;

			public Stream(int nameIndex, AttributeType type, UInt64 size)
			{
				NameIndex = nameIndex;
				Type = type;
				Size = size;
			}

			public List<Fragment> Fragments
			{
				get
				{
					if (_fragments == null)
						_fragments = new List<Fragment>(5);

					return _fragments;
				}
			}
		}

		/// <summary>
		/// Node struct for file and directory entries
		/// </summary>
		/// <remarks>
		/// We keep this as small as possible to reduce footprint for large volume.
		/// </remarks>
		private struct Node
		{
			public Attributes Attributes;
			public UInt32 ParentNodeIndex;
			public UInt64 Size;
			public int NameIndex;
			public byte NameType;
		}

		/// <summary>
		/// Attributes which didn't fit in the main MFT record of a file. This is common for heavily
		/// fragmented files and for files with many hard links.
		/// </summary>
		private struct ExtensionRecord
		{
			public UInt32 BaseNodeIndex;
			public UInt16 BaseSequenceNumber;
			public Node Node;
			public List<Stream> Streams;
		}

		/// <summary>
		/// Contains extra information not required for basic purposes.
		/// </summary>
		private struct StandardInformation
		{
			public UInt64 CreationTime;
			public UInt64 LastAccessTime;
			public UInt64 LastChangeTime;

			public StandardInformation(
				UInt64 creationTime,
				UInt64 lastAccessTime,
				UInt64 lastChangeTime
				)
			{
				CreationTime = creationTime;
				LastAccessTime = lastAccessTime;
				LastChangeTime = lastChangeTime;
			}
		}

		#endregion

		#region Diagnostic Event Args

		/// <summary>
		/// Event args for diagnostic messages from NtfsReader
		/// </summary>
		public class DiagnosticEventArgs : EventArgs
		{
			/// <summary>
			/// Severity level: "Debug", "Information", "Warning", "Error"
			/// </summary>
			public string Level { get; private set; }
			
			/// <summary>
			/// The diagnostic message
			/// </summary>
			public string Message { get; private set; }

			public DiagnosticEventArgs(string level, string message)
			{
				Level = level;
				Message = message;
			}
		}

		#endregion

		#region Private Classes (Wrappers)

		/// <summary>
		/// Add some functionality to the basic stream
		/// </summary>
		private sealed class FragmentWrapper : IFragment
		{
			StreamWrapper _owner;
			Fragment _fragment;

			public FragmentWrapper(StreamWrapper owner, Fragment fragment)
			{
				_owner = owner;
				_fragment = fragment;
			}

			#region IFragment Members

			public ulong Lcn
			{
				get { return _fragment.Lcn; }
			}

			public ulong NextVcn
			{
				get { return _fragment.NextVcn; }
			}

			#endregion
		}

		/// <summary>
		/// Add some functionality to the basic stream
		/// </summary>
		private sealed class StreamWrapper : IStream
		{
			NtfsReader _reader;
			NodeWrapper _parentNode;
			int _streamIndex;

			public StreamWrapper(NtfsReader reader, NodeWrapper parentNode, int streamIndex)
			{
				_reader = reader;
				_parentNode = parentNode;
				_streamIndex = streamIndex;
			}

			#region IStream Members

			public string Name
			{
				get 
				{
					return _reader.GetNameFromIndex(_reader._streams[_parentNode.NodeIndex][_streamIndex].NameIndex);
				}
			}

			public UInt64 Size
			{
				get
				{
					return _reader._streams[_parentNode.NodeIndex][_streamIndex].Size;
				}
			}

			public IList<IFragment> Fragments
			{
				get 
				{
					//if ((_reader._retrieveMode & RetrieveMode.Fragments) != RetrieveMode.Fragments)
					//    throw new NotSupportedException("The fragments haven't been retrieved. Make sure to use the proper RetrieveMode.");

					IList<Fragment> fragments =
						_reader._streams[_parentNode.NodeIndex][_streamIndex].Fragments;

					if (fragments == null || fragments.Count == 0)
						return null;

					List<IFragment> newFragments = new List<IFragment>();
					foreach (Fragment fragment in fragments)
						newFragments.Add(new FragmentWrapper(this, fragment));

					return newFragments;
				}
			}

			#endregion
		}

		/// <summary>
		/// Add some functionality to the basic node
		/// </summary>
		private sealed class NodeWrapper : INode
		{
			NtfsReader _reader;
			UInt32 _nodeIndex;
			Node _node;
			string _fullName;

			public NodeWrapper(NtfsReader reader, UInt32 nodeIndex, Node node)
			{
				_reader = reader;
				_nodeIndex = nodeIndex;
				_node = node;
			}

			public UInt32 NodeIndex
			{
				get { return _nodeIndex; }
			}

			public UInt32 ParentNodeIndex
			{
				get { return _node.ParentNodeIndex; }
			}

			public Attributes Attributes
			{
				get { return _node.Attributes; }
			}

			public string Name
			{
				get { return _reader.GetNameFromIndex(_node.NameIndex); }
			}

			public UInt64 Size
			{
				get { return _node.Size; }
			}

			public string FullName
			{
				get
				{
					if (_fullName == null)
						_fullName = _reader.GetNodeFullNameCore(_nodeIndex);

					return _fullName;
				}
			}

			public IList<IStream> Streams
			{
				get 
				{
					if (_reader._streams == null)
						throw new NotSupportedException("The streams haven't been retrieved. Make sure to use the proper RetrieveMode.");

					Stream[] streams = _reader._streams[_nodeIndex];
					if (streams == null)
						return null;

					List<IStream> newStreams = new List<IStream>();
					for (int i = 0; i < streams.Length; ++i)
						newStreams.Add(new StreamWrapper(_reader, this, i));

					return newStreams;
				}
			}

			#region INode Members

			public DateTime CreationTime
			{
				get 
				{
					if (_reader._standardInformations == null)
						throw new NotSupportedException("The StandardInformation haven't been retrieved. Make sure to use the proper RetrieveMode.");

					return DateTime.FromFileTimeUtc((Int64)_reader._standardInformations[_nodeIndex].CreationTime);
				}
			}

			public DateTime LastChangeTime
			{
				get 
				{
					if (_reader._standardInformations == null)
						throw new NotSupportedException("The StandardInformation haven't been retrieved. Make sure to use the proper RetrieveMode.");

					return DateTime.FromFileTimeUtc((Int64)_reader._standardInformations[_nodeIndex].LastChangeTime);
				}
			}

			public DateTime LastAccessTime
			{
				get 
				{
					if (_reader._standardInformations == null)
						throw new NotSupportedException("The StandardInformation haven't been retrieved. Make sure to use the proper RetrieveMode.");

					return DateTime.FromFileTimeUtc((Int64)_reader._standardInformations[_nodeIndex].LastAccessTime);
				}
			}

			#endregion
		}

		/// <summary>
		/// Simple structure of available disk informations.
		/// </summary>
		private sealed class DiskInfoWrapper : IDiskInfo
		{
			public UInt16 BytesPerSector;
			public byte SectorsPerCluster;
			public UInt64 TotalSectors;
			public UInt64 MftStartLcn;
			public UInt64 Mft2StartLcn;
			public UInt32 ClustersPerMftRecord;
			public UInt32 ClustersPerIndexRecord;
			public UInt64 BytesPerMftRecord;
			public UInt64 BytesPerCluster;
			public UInt64 TotalClusters;

			#region IDiskInfo Members

			ushort IDiskInfo.BytesPerSector
			{
				get { return BytesPerSector; }
			}

			byte IDiskInfo.SectorsPerCluster
			{
				get { return SectorsPerCluster; }
			}

			ulong IDiskInfo.TotalSectors
			{
				get { return TotalSectors; }
			}

			ulong IDiskInfo.MftStartLcn
			{
				get { return MftStartLcn; }
			}

			ulong IDiskInfo.Mft2StartLcn
			{
				get { return Mft2StartLcn; }
			}

			uint IDiskInfo.ClustersPerMftRecord
			{
				get { return ClustersPerMftRecord; }
			}

			uint IDiskInfo.ClustersPerIndexRecord
			{
				get { return ClustersPerIndexRecord; }
			}

			ulong IDiskInfo.BytesPerMftRecord
			{
				get { return BytesPerMftRecord; }
			}

			ulong IDiskInfo.BytesPerCluster
			{
				get { return BytesPerCluster; }
			}

			ulong IDiskInfo.TotalClusters
			{
				get { return TotalClusters; }
			}

			#endregion
		}

		#endregion

		#region Constants

		private const UInt64 VIRTUALFRAGMENT = 18446744073709551615; // _UI64_MAX - 1 */
		private const UInt32 ROOTDIRECTORY = 5;
		private const byte DOSNAME = 2;
		private const uint MIN_BOOT_SECTOR_SIZE = 512;
		private const uint MAX_SUPPORTED_SECTOR_SIZE = 8192;

		#endregion

		#region Static Properties

		/// <summary>
		/// Enable verbose diagnostic logging (Debug level messages).
		/// When false (default), only Information, Warning, and Error messages are logged.
		/// Set to true when troubleshooting specific issues.
		/// </summary>
		public static bool EnableVerboseDiagnostics { get; set; } = false;

		#endregion

		SafeFileHandle _volumeHandle;
		DiskInfoWrapper _diskInfo;
		Node[] _nodes;
		StandardInformation[] _standardInformations;
		Stream[][] _streams;
		DriveInfo _driveInfo;
		List<string> _names = new List<string>();
		RetrieveMode _retrieveMode;
		uint _physicalSectorSize = 512; // Default physical sector size, updated after querying drive

		//preallocate a lot of space for the strings to avoid too much dictionary resizing
		//use ordinal comparison to improve performance
		//this will be deallocated once the MFT reading is finished
		Dictionary<string, int> _nameIndex = new Dictionary<string, int>(128 * 1024, StringComparer.Ordinal);

		#region Events

		/// <summary>
		/// Raised once the bitmap data has been read.
		/// </summary>
		public event EventHandler BitmapDataAvailable;

		private void OnBitmapDataAvailable()
		{
			if (BitmapDataAvailable != null)
				BitmapDataAvailable(this, EventArgs.Empty);
		}

		/// <summary>
		/// Raised when a diagnostic message needs to be logged.
		/// Subscribe to this event to capture internal NtfsReader diagnostics.
		/// </summary>
		public static event EventHandler<DiagnosticEventArgs> DiagnosticMessage;

		/// <summary>
		/// Raise a diagnostic message event
		/// </summary>
		private static void OnDiagnosticMessage(string level, string message, params object[] args)
		{
			var handler = DiagnosticMessage;
			if (handler != null)
			{
				string formattedMessage = args != null && args.Length > 0 
					? string.Format(message, args) 
					: message;
				handler(null, new DiagnosticEventArgs(level, formattedMessage));
			}
		}

		#endregion

		#region Helpers

		/// <summary>
		/// Allocate or retrieve an existing index for the particular string.
		/// </summary>
		///<remarks>
		/// In order to mimize memory usage, we reuse string as much as possible.
		///</remarks>
		private int GetNameIndex(string name)
		{
			int existingIndex;
			if (_nameIndex.TryGetValue(name, out existingIndex))
				return existingIndex;

			_names.Add(name);
			_nameIndex[name] = _names.Count - 1;

			return _names.Count - 1;
		}

		/// <summary>
		/// Get the string from our stringtable from the given index.
		/// </summary>
		private string GetNameFromIndex(int nameIndex)
		{
			return nameIndex == 0 ? null : _names[nameIndex];
		}

		private Stream SearchStream(List<Stream> streams, AttributeType streamType)
		{
			foreach (Stream stream in streams)
				if (stream.Type == streamType)
					return stream;
			return null;
		}

		private Stream SearchStream(List<Stream> streams, AttributeType streamType, int streamNameIndex)
		{
			foreach (Stream stream in streams)
				if (stream.Type == streamType && stream.NameIndex == streamNameIndex)
					return stream;
			return null;
		}

		/// <summary>
		/// Query the physical sector size from the drive.
		/// This is needed to support 4K native sector drives (Advanced Format).
		/// </summary>
		private uint GetPhysicalSectorSize()
		{
			try
			{
				var query = new STORAGE_PROPERTY_QUERY();
				query.PropertyId = StorageAccessAlignmentProperty;
				query.QueryType = PropertyStandardQuery;
				query.AdditionalParameters = 0;

				var descriptor = new STORAGE_ACCESS_ALIGNMENT_DESCRIPTOR();

				uint bytesReturned;
				bool success = DeviceIoControl(
					_volumeHandle,
					IOCTL_STORAGE_QUERY_PROPERTY,
					ref query,
					(uint)Marshal.SizeOf(typeof(STORAGE_PROPERTY_QUERY)),
					ref descriptor,
					(uint)Marshal.SizeOf(typeof(STORAGE_ACCESS_ALIGNMENT_DESCRIPTOR)),
					out bytesReturned,
					IntPtr.Zero);

				if (success && descriptor.BytesPerPhysicalSector > 0)
				{
					// Return the physical sector size, but ensure it's at least MIN_BOOT_SECTOR_SIZE
					uint sectorSize = Math.Max(MIN_BOOT_SECTOR_SIZE, descriptor.BytesPerPhysicalSector);

					// For safety, cap at MAX_SUPPORTED_SECTOR_SIZE (supports future larger sector drives)
					if (sectorSize > MAX_SUPPORTED_SECTOR_SIZE)
						sectorSize = MAX_SUPPORTED_SECTOR_SIZE;

					return sectorSize;
				}
			}
			catch
			{
				// Fall back to MIN_BOOT_SECTOR_SIZE if query fails
			}

			// Default to MIN_BOOT_SECTOR_SIZE bytes if we can't determine
			return MIN_BOOT_SECTOR_SIZE;
		}

		/// <summary>
		/// Gets the effective sector size for alignment requirements.
		/// Uses the larger of logical and physical sector sizes to ensure alignment
		/// on both legacy and 4K native sector drives.
		/// </summary>
		private uint EffectiveSectorSize
		{
			get { return Math.Max(_diskInfo.BytesPerSector, _physicalSectorSize); }
		}

		/// <summary>
		/// Get the actual read size needed to satisfy sector alignment requirements.
		/// On 4K native sector drives, reads must be a multiple of the sector size.
		/// When BytesPerMftRecord (e.g., 1024) is smaller than BytesPerSector (e.g., 4096),
		/// we need to read at least one full sector.
		/// </summary>
		/// <param name="requestedSize">The number of bytes we want to read</param>
		/// <returns>The actual size to read, rounded up to sector boundary if necessary</returns>
		private UInt64 GetAlignedReadSize(UInt64 requestedSize)
		{
			uint sectorSize = EffectiveSectorSize;
			
			if (requestedSize < sectorSize)
			{
				OnDiagnosticMessage("Information", "Read size adjusted from {0} to {1} bytes to match sector size", 
					requestedSize, sectorSize);
				return sectorSize;
			}
			
			// If requested size is not a multiple of sector size, round up
			if (requestedSize % sectorSize != 0)
			{
				UInt64 alignedSize = ((requestedSize / sectorSize) + 1) * sectorSize;
				OnDiagnosticMessage("Information", "Read size adjusted from {0} to {1} bytes to align to sector boundary", 
					requestedSize, alignedSize);
				return alignedSize;
			}
			
			return requestedSize;
		}

		#endregion

		#region File Reading Wrappers

		/// <param name="len">Number of bytes to read, rounded up to whole sectors</param>
		/// <param name="needed">Number of bytes which are really needed</param>
		private unsafe void ReadFile(byte* buffer, UInt64 len, UInt64 absolutePosition, UInt64 needed)
		{
			NativeOverlapped overlapped = new NativeOverlapped(absolutePosition);

			// Only log read attempts if verbose diagnostics enabled
			if (EnableVerboseDiagnostics)
			{
				OnDiagnosticMessage("Debug", "ReadFile attempt: len={0}, pos={1}, OffsetLow={2}, OffsetHigh={3}", 
					len, absolutePosition, overlapped.OffsetLow, overlapped.OffsetHigh);
			}

			uint read;
			bool success = ReadFile(_volumeHandle, (IntPtr)buffer, (uint)len, out read, ref overlapped);
			
			if (!success)
			{
				// ALWAYS log errors regardless of verbose flag
				int errorCode = Marshal.GetLastWin32Error();
				OnDiagnosticMessage("Error", "ReadFile FAILED: ErrorCode={0}, BytesRead={1}, Length={2}, Position={3}", 
					errorCode, read, len, absolutePosition);
				throw new Exception($"Unable to read volume information (Win32 Error: {errorCode})");
			}

			if (read != (uint)len)
			{
				// ALWAYS log warnings regardless of verbose flag
				OnDiagnosticMessage("Warning", "ReadFile partial read: requested={0}, actual={1}", len, read);
				// The rest of the buffer would still contain older data, which must not be used
				if (read < needed)
					throw new Exception($"Unable to read volume information (needed {needed} bytes, got {read})");
			}
			
			// Only log successful reads if verbose diagnostics enabled
			if (EnableVerboseDiagnostics)
			{
				OnDiagnosticMessage("Debug", "ReadFile success: {0} bytes at position {1}", read, absolutePosition);
			}
		}

		private unsafe void ReadFile(byte* buffer, UInt64 len, UInt64 absolutePosition)
		{
			ReadFile(buffer, len, absolutePosition, len);
		}

		#endregion

		#region Ntfs Interpretor

		/// <summary>
		/// Read the next contiguous block of information on disk
		/// </summary>
		private unsafe bool ReadNextChunk(
			byte* buffer,
			UInt32 bufferSize,
			UInt32 nodeIndex,
			int fragmentIndex,
			Stream dataStream,
			ref UInt64 BlockStart,
			ref UInt64 BlockEnd,
			ref UInt64 Vcn,
			ref UInt64 RealVcn
			)
		{
			BlockStart = nodeIndex;
			BlockEnd = BlockStart + bufferSize / _diskInfo.BytesPerMftRecord;
			if (BlockEnd > dataStream.Size * 8)
				BlockEnd = dataStream.Size * 8;

			UInt64 u1 = 0;

			int fragmentCount = dataStream.Fragments.Count;
			while (fragmentIndex < fragmentCount)
			{
				Fragment fragment = dataStream.Fragments[fragmentIndex];

				/* Calculate Inode at the end of the fragment. */
				u1 = (RealVcn + fragment.NextVcn - Vcn) * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster / _diskInfo.BytesPerMftRecord;

				if (u1 > nodeIndex)
					break;

				do
				{
					if (fragment.Lcn != VIRTUALFRAGMENT)
						RealVcn = RealVcn + fragment.NextVcn - Vcn;

					Vcn = fragment.NextVcn;

					if (++fragmentIndex >= fragmentCount)
						break;

				} while (fragment.Lcn == VIRTUALFRAGMENT);
			}

			if (fragmentIndex >= fragmentCount)
				return false;

			if (BlockEnd >= u1)
				BlockEnd = u1;

			// Calculate the requested position and size
			ulong basePosition =
				(dataStream.Fragments[fragmentIndex].Lcn - RealVcn) * _diskInfo.BytesPerSector *
					_diskInfo.SectorsPerCluster;

			ulong requestedPosition = basePosition + BlockStart * _diskInfo.BytesPerMftRecord;
			UInt64 requestedReadSize = (BlockEnd - BlockStart) * _diskInfo.BytesPerMftRecord;

			// Use the shared EffectiveSectorSize property for consistency
			ulong sectorSize = EffectiveSectorSize;

			// CRITICAL: Align position DOWN to sector boundary for 4K native sector drives
			// When BytesPerMftRecord < BytesPerSector, the calculated position may not be sector-aligned
			ulong alignedPosition = (requestedPosition / sectorSize) * sectorSize;
			ulong offsetInSector = requestedPosition - alignedPosition;

			// Calculate aligned read size (must include offset + requested data)
			UInt64 totalNeeded = offsetInSector + requestedReadSize;
			UInt64 alignedReadSize = GetAlignedReadSize(totalNeeded);

			// Safety check: ensure we don't read more than the buffer can hold
			if (alignedReadSize > bufferSize)
			{
				alignedReadSize = bufferSize;
				// Safety check: ensure alignedReadSize >= offsetInSector to prevent underflow
				if (alignedReadSize < offsetInSector)
				{
					OnDiagnosticMessage("Error", "Buffer too small for sector-aligned read: buffer={0}, offset={1}", 
						bufferSize, offsetInSector);
					return false;
				}
				// Recalculate how much actual data we can get after offset
				UInt64 availableData = alignedReadSize - offsetInSector;
				// Adjust BlockEnd based on available data
				BlockEnd = BlockStart + (availableData / _diskInfo.BytesPerMftRecord);
			}

			// Log position alignment if it occurred
			if (offsetInSector > 0 && EnableVerboseDiagnostics)
			{
				OnDiagnosticMessage("Debug", "Position aligned from {0} to {1}, offset={2}", 
					requestedPosition, alignedPosition, offsetInSector);
			}

			// Read from sector-aligned position
			ReadFile(buffer, alignedReadSize, alignedPosition, offsetInSector + (BlockEnd - BlockStart) * _diskInfo.BytesPerMftRecord);

			// If we had to align the position, shift the data to the beginning of the buffer
			// This ensures the caller sees MFT records starting at buffer[0] as expected
			if (offsetInSector > 0)
			{
				// Move data so it starts at buffer[0]
				// Use Buffer.MemoryCopy for efficient bulk memory operations
				ulong bytesToMove = alignedReadSize - offsetInSector;
				// Safety check: ensure we don't copy more than the buffer can hold
				if (bytesToMove > bufferSize)
					bytesToMove = bufferSize;
				Buffer.MemoryCopy(buffer + offsetInSector, buffer, bufferSize, (long)bytesToMove);
			}

			return true;
		}

		/// <summary>
		/// Gather basic disk information we need to interpret data
		/// </summary>
		private unsafe void InitializeDiskInfo()
		{
			// Change from "Debug" to "Information" so it's always logged
			OnDiagnosticMessage("Information", "Initializing disk information");

			// Query actual physical sector size from the drive (handles 4K native drives)
			_physicalSectorSize = GetPhysicalSectorSize();

			// Allocate buffer aligned to actual physical sector size
			byte[] volumeData = new byte[_physicalSectorSize];

			fixed (byte* ptr = volumeData)
			{
				ReadFile(ptr, _physicalSectorSize, 0, MIN_BOOT_SECTOR_SIZE);

				BootSector* bootSector = (BootSector*)ptr;

				if (bootSector->Signature != 0x202020205346544E)
				{
					OnDiagnosticMessage("Error", "Invalid NTFS signature: 0x{0:X}", bootSector->Signature);
					throw new Exception("This is not an NTFS disk.");
				}

				// Change from "Debug" to "Information" - this is important milestone
				OnDiagnosticMessage("Information", "Valid NTFS disk detected");

				DiskInfoWrapper diskInfo = new DiskInfoWrapper();
				diskInfo.BytesPerSector = bootSector->BytesPerSector;
				diskInfo.SectorsPerCluster = bootSector->SectorsPerCluster;
				diskInfo.TotalSectors = bootSector->TotalSectors;
				diskInfo.MftStartLcn = bootSector->MftStartLcn;
				diskInfo.Mft2StartLcn = bootSector->Mft2StartLcn;
				diskInfo.ClustersPerMftRecord = bootSector->ClustersPerMftRecord;
				diskInfo.ClustersPerIndexRecord = bootSector->ClustersPerIndexRecord;

				if (bootSector->ClustersPerMftRecord >= 128)
					diskInfo.BytesPerMftRecord = ((ulong)1 << (byte)(256 - (byte)bootSector->ClustersPerMftRecord));
				else
					diskInfo.BytesPerMftRecord = diskInfo.ClustersPerMftRecord * diskInfo.BytesPerSector * diskInfo.SectorsPerCluster;

				diskInfo.BytesPerCluster = (UInt64)diskInfo.BytesPerSector * (UInt64)diskInfo.SectorsPerCluster;

				if (diskInfo.SectorsPerCluster > 0)
					diskInfo.TotalClusters = diskInfo.TotalSectors / diskInfo.SectorsPerCluster;

				OnDiagnosticMessage("Information", "Disk Info - BytesPerSector={0}, SectorsPerCluster={1}, BytesPerMftRecord={2}, TotalClusters={3}",
					diskInfo.BytesPerSector, diskInfo.SectorsPerCluster, diskInfo.BytesPerMftRecord, diskInfo.TotalClusters);

				_diskInfo = diskInfo;
			}
		}

		/// <summary>
		/// Used to check/adjust data before we begin to interpret it
		/// </summary>
		private unsafe void FixupRawMftdata(byte* buffer, UInt64 len)
{
    FileRecordHeader* ntfsFileRecordHeader = (FileRecordHeader*)buffer;

    if (ntfsFileRecordHeader->RecordHeader.Type != RecordType.File)
        return;

    UInt16* wordBuffer = (UInt16*)buffer;
    UInt16* UpdateSequenceArray = (UInt16*)(buffer + ntfsFileRecordHeader->RecordHeader.UsaOffset);

    // CRITICAL FIX: The increment is based on the LOGICAL sector size used when formatting the MFT record,
    // NOT the physical sector size of the drive.  For MFT records, this is derived from the UsaCount. 
    // UsaCount = 1 (sequence number) + number of 512-byte sectors in the MFT record
    // So a 1024-byte MFT has UsaCount=3: 1 + (1024/512) = 1 + 2 = 3

    // Calculate the logical sector size used in this MFT record
    UInt32 logicalSectorSize;
    if (ntfsFileRecordHeader->RecordHeader.UsaCount > 1)
    {
        // UsaCount - 1 = number of sectors, so sector size = MFT record size / (UsaCount - 1)
        logicalSectorSize = (UInt32)(_diskInfo.BytesPerMftRecord / (UInt32)(ntfsFileRecordHeader->RecordHeader.UsaCount - 1));
    }
    else
    {
        // Fallback to physical sector size if UsaCount is invalid
        logicalSectorSize = _diskInfo.BytesPerSector;
    }

    UInt32 increment = logicalSectorSize / sizeof(UInt16);
    UInt32 Index = increment - 1;

    // Only log if verbose diagnostics enabled
    if (EnableVerboseDiagnostics)
    {
        OnDiagnosticMessage("Debug", "FixupRawMftdata - len={0}, UsaCount={1}, BytesPerSector={2}, logicalSectorSize={3}, increment={4}",
            len, ntfsFileRecordHeader->RecordHeader.UsaCount, _diskInfo.BytesPerSector, logicalSectorSize, increment);
    }

    // Calculate how many sectors actually fit in the buffer we have
    UInt32 sectorsInBuffer = (UInt32)(len / logicalSectorSize);
    if (len % logicalSectorSize != 0)
        sectorsInBuffer++;

    UInt32 actualFixupsNeeded = Math.Min((UInt32)(ntfsFileRecordHeader->RecordHeader.UsaCount - 1), sectorsInBuffer);

    if (EnableVerboseDiagnostics)
    {
        OnDiagnosticMessage("Debug", "FixupRawMftdata - sectorsInBuffer={0}, actualFixupsNeeded={1}",
            sectorsInBuffer, actualFixupsNeeded);
    }

    for (int i = 1; i <= actualFixupsNeeded; i++)
    {
        if (Index * sizeof(UInt16) >= len)
        {
            OnDiagnosticMessage("Error", "USA fixup index out of bounds - Index={0}, len={1}, i={2}, UsaCount={3}, actualFixupsNeeded={4}",
                Index, len, i, ntfsFileRecordHeader->RecordHeader.UsaCount, actualFixupsNeeded);
            throw new Exception("USA data indicates that data is missing, the MFT may be corrupt.");
        }

        if (wordBuffer[Index] != UpdateSequenceArray[0])
        {
            OnDiagnosticMessage("Error", "USA fixup mismatch at Index={0} - expected={1}, actual={2}",
                Index, UpdateSequenceArray[0], wordBuffer[Index]);
            throw new Exception("USA fixup word is not equal to the Update Sequence Number, the MFT may be corrupt.");
        }

        wordBuffer[Index] = UpdateSequenceArray[i];
        Index = Index + increment;
    }

    if (EnableVerboseDiagnostics)
    {
        OnDiagnosticMessage("Debug", "FixupRawMftdata completed successfully");
    }
}

		/// <summary>
		/// Decode the RunLength value.
		/// </summary>
		private static unsafe Int64 ProcessRunLength(byte* runData, UInt32 runDataLength, Int32 runLengthSize, ref UInt32 index)
		{
			Int64 runLength = 0;
			byte* runLengthBytes = (byte*)&runLength;
			for (int i = 0; i < runLengthSize; i++)
			{
				runLengthBytes[i] = runData[index];
				if (++index >= runDataLength)
					throw new Exception("Datarun is longer than buffer, the MFT may be corrupt.");
			}
			return runLength;
		}

		/// <summary>
		/// Decode the RunOffset value.
		/// </summary>
		private static unsafe Int64 ProcessRunOffset(byte* runData, UInt32 runDataLength, Int32 runOffsetSize, ref UInt32 index)
		{
			Int64 runOffset = 0;
			byte* runOffsetBytes = (byte*)&runOffset;

			int i;
			for (i = 0; i < runOffsetSize; i++)
			{
				runOffsetBytes[i] = runData[index];
				if (++index >= runDataLength)
					throw new Exception("Datarun is longer than buffer, the MFT may be corrupt.");
			}

			//process negative values (sparse runs have no offset at all)
			if (i > 0 && runOffsetBytes[i - 1] >= 0x80)
				while (i < 8)
					runOffsetBytes[i++] = 0xFF;

			return runOffset;
		}

		/// <summary>
		/// Read the data that is specified in a RunData list from disk into memory,
		/// skipping the first Offset bytes.
		/// </summary>
		private unsafe byte[] ProcessNonResidentData(
			byte* RunData,
			UInt32 RunDataLength,
			UInt64 Offset,         /* Bytes to skip from begin of data. */
			UInt64 WantedLength    /* Number of bytes to read. */
			)
		{
			/* Sanity check. */
			if (RunData == null || RunDataLength == 0)
				throw new Exception("nothing to read");

			if (WantedLength >= UInt32.MaxValue)
				throw new Exception("too many bytes to read");

			/* We have to round up the WantedLength to the nearest sector. For some
			   reason or other Microsoft has decided that raw reading from disk can
			   only be done by whole sector, even though ReadFile() accepts it's
			   parameters in bytes. */
			if (WantedLength % _diskInfo.BytesPerSector > 0)
				WantedLength += _diskInfo.BytesPerSector - (WantedLength % _diskInfo.BytesPerSector);

			/* Walk through the RunData and read the requested data from disk. */
			UInt32 Index = 0;
			Int64 Lcn = 0;
			Int64 Vcn = 0;

			byte[] buffer = new byte[WantedLength];

			fixed (byte* bufPtr = buffer)
			{
				while (RunData[Index] != 0)
				{
					/* Decode the RunData and calculate the next Lcn. */
					Int32 RunLengthSize = (RunData[Index] & 0x0F);
					Int32 RunOffsetSize = ((RunData[Index] & 0xF0) >> 4);
					
					if (++Index >= RunDataLength)
						throw new Exception("Error: datarun is longer than buffer, the MFT may be corrupt.");

					Int64 RunLength =
						ProcessRunLength(RunData, RunDataLength, RunLengthSize, ref Index);

					Int64 RunOffset =
						ProcessRunOffset(RunData, RunDataLength, RunOffsetSize, ref Index);

					// Ignore virtual extents.
					if (RunOffset == 0 || RunLength == 0)
						continue;

					Lcn += RunOffset;
					Vcn += RunLength;

					/* Determine how many and which bytes we want to read. If we don't need
					   any bytes from this extent then loop. */
					UInt64 ExtentVcn = (UInt64)((Vcn - RunLength) * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);
					UInt64 ExtentLcn = (UInt64)(Lcn * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);
					UInt64 ExtentLength = (UInt64)(RunLength * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);

					if (Offset >= ExtentVcn + ExtentLength)
						continue;

					if (Offset > ExtentVcn)
					{
						ExtentLcn = ExtentLcn + Offset - ExtentVcn;
						ExtentLength = ExtentLength - (Offset - ExtentVcn);
						ExtentVcn = Offset;
					}

					if (Offset + WantedLength <= ExtentVcn)
						continue;

					if (Offset + WantedLength < ExtentVcn + ExtentLength)
						ExtentLength = Offset + WantedLength - ExtentVcn;

					if (ExtentLength == 0)
						continue;

					ReadFile(bufPtr + ExtentVcn - Offset, ExtentLength, ExtentLcn);
				}
			}

			return buffer;
		}

		/// <summary>
		/// Process each attributes and gather information when necessary
		/// </summary>
		private unsafe void ProcessAttributes(ref Node node, UInt32 nodeIndex, byte* ptr, UInt64 BufLength, UInt16 instance, int depth, List<Stream> streams, bool isMftNode)
		{
			Attribute* attribute = null;
			for (uint AttributeOffset = 0; AttributeOffset < BufLength; AttributeOffset = AttributeOffset + attribute->Length)
			{
				attribute = (Attribute*)(ptr + AttributeOffset);

				// exit the loop if end-marker.
				if ((AttributeOffset + 4 <= BufLength) &&
					(*(UInt32*)attribute == 0xFFFFFFFF))
					break;

				//make sure we did read the data correctly
				if ((AttributeOffset + 4 > BufLength) || attribute->Length < 3 ||
					(AttributeOffset + attribute->Length > BufLength))
					throw new Exception("Error: attribute in Inode %I64u is bigger than the data, the MFT may be corrupt.");

				//attributes list needs to be processed at the end
				if (attribute->AttributeType == AttributeType.AttributeAttributeList)
					continue;

				/* If the Instance does not equal the AttributeNumber then ignore the attribute.
				   This is used when an AttributeList is being processed and we only want a specific
				   instance. */
				if ((instance != 65535) && (instance != attribute->AttributeNumber))
					continue;

				if (attribute->Nonresident == 0)
				{
					ResidentAttribute* residentAttribute = (ResidentAttribute*)attribute;

					switch (attribute->AttributeType)
					{
						case AttributeType.AttributeFileName:
							AttributeFileName* attributeFileName = (AttributeFileName*)(ptr + AttributeOffset + residentAttribute->ValueOffset);

							if (attributeFileName->ParentDirectory.InodeNumberHighPart > 0)
								throw new NotSupportedException("48 bits inode are not supported to reduce memory footprint.");

							//a file has one name per hard link, plus DOS names. Keep the first which isn't a DOS name,
							//and always take the name and the parent directory from the same one.
							if (node.NameIndex == 0 || (node.NameType == DOSNAME && attributeFileName->NameType != DOSNAME))
							{
								node.ParentNodeIndex = attributeFileName->ParentDirectory.InodeNumberLowPart;
								node.NameIndex = GetNameIndex(new string(&attributeFileName->Name, 0, attributeFileName->NameLength));
								node.NameType = attributeFileName->NameType;
							}

							break;

						case AttributeType.AttributeStandardInformation:
							AttributeStandardInformation* attributeStandardInformation = (AttributeStandardInformation*)(ptr + AttributeOffset + residentAttribute->ValueOffset);

							node.Attributes |= (Attributes)attributeStandardInformation->FileAttributes;

							if ((_retrieveMode & RetrieveMode.StandardInformations) == RetrieveMode.StandardInformations)
								_standardInformations[nodeIndex] =
									new StandardInformation(
										attributeStandardInformation->CreationTime,
										attributeStandardInformation->LastAccessTime,
										attributeStandardInformation->FileChangeTime
									);

							break;

						case AttributeType.AttributeData:
							//named data attributes are alternate streams (e.g. Zone.Identifier), not the file's content
							if (attribute->NameLength == 0)
								node.Size = residentAttribute->ValueLength;
							break;
					}
				}
				else
				{
					NonResidentAttribute* nonResidentAttribute = (NonResidentAttribute*)attribute;

					//the sizes are only valid in the first extent of an attribute
					UInt64 dataSize = nonResidentAttribute->StartingVcn == 0 ? nonResidentAttribute->DataSize : 0;

					//anything after the initialized part of the MFT is whatever was on the disk before
					if (isMftNode && nonResidentAttribute->InitializedSize > 0 && dataSize > nonResidentAttribute->InitializedSize)
						dataSize = nonResidentAttribute->InitializedSize;

					//save the length (number of bytes) of the data, ignoring alternate streams.
					if (attribute->AttributeType == AttributeType.AttributeData && attribute->NameLength == 0 && dataSize != 0)
						node.Size = dataSize;

					if (streams != null)
					{
						//extract the stream name
						int streamNameIndex = 0;
						if (attribute->NameLength > 0)
							streamNameIndex = GetNameIndex(new string((char*)(ptr + AttributeOffset + attribute->NameOffset), 0, (int)attribute->NameLength));

						//find or create the stream
						Stream stream = 
							SearchStream(streams, attribute->AttributeType, streamNameIndex);

						if (stream == null)
						{
							stream = new Stream(streamNameIndex, attribute->AttributeType, dataSize);
							streams.Add(stream);
						}
						else if (stream.Size == 0)
							stream.Size = dataSize;

						//we need the fragment of the MFTNode so retrieve them this time
						//even if fragments aren't normally read
						if (isMftNode || (_retrieveMode & RetrieveMode.Fragments) == RetrieveMode.Fragments)
							ProcessFragments(
								ref node,
								stream,
								ptr + AttributeOffset + nonResidentAttribute->RunArrayOffset,
								attribute->Length - nonResidentAttribute->RunArrayOffset,
								nonResidentAttribute->StartingVcn
							);
					}
				}
			}

			//for (uint AttributeOffset = 0; AttributeOffset < BufLength; AttributeOffset = AttributeOffset + attribute->Length)
			//{
			//    attribute = (Attribute*)&ptr[AttributeOffset];

			//    if (*(UInt32*)attribute == 0xFFFFFFFF)
			//        break;

			//    if (attribute->AttributeType != AttributeType.AttributeAttributeList)
			//        continue;

			//    if (attribute->Nonresident == 0)
			//    {
			//        ResidentAttribute* residentAttribute = (ResidentAttribute*)attribute;

			//        ProcessAttributeList(
			//            node,
			//            ptr + AttributeOffset + residentAttribute->ValueOffset,
			//            residentAttribute->ValueLength,
			//            depth
			//            );
			//    }
			//    else
			//    {
			//        NonResidentAttribute* nonResidentAttribute = (NonResidentAttribute*)attribute;

			//        byte[] buffer =
			//            ProcessNonResidentData(
			//                ptr + AttributeOffset + nonResidentAttribute->RunArrayOffset,
			//                attribute->Length - nonResidentAttribute->RunArrayOffset,
			//                0,
			//                nonResidentAttribute->DataSize
			//          );

			//        fixed (byte* bufPtr = buffer)
			//            ProcessAttributeList(node, bufPtr, nonResidentAttribute->DataSize, depth + 1);
			//    }
			//}
		}

		//private unsafe void ProcessAttributeList(Node mftNode, Node node, byte* ptr, UInt64 bufLength, int depth, InterpretMode interpretMode)
		//{
		//    if (ptr == null || bufLength == 0)
		//        return;

		//    if (depth > 1000)
		//        throw new Exception("Error: infinite attribute loop, the MFT may be corrupt.");

		//    AttributeList* attribute = null;
		//    for (uint AttributeOffset = 0; AttributeOffset < bufLength; AttributeOffset = AttributeOffset + attribute->Length)
		//    {
		//        attribute = (AttributeList*)&ptr[AttributeOffset];

		//        /* Exit if no more attributes. AttributeLists are usually not closed by the
		//           0xFFFFFFFF endmarker. Reaching the end of the buffer is therefore normal and
		//           not an error. */
		//        if (AttributeOffset + 3 > bufLength) break;
		//        if (*(UInt32*)attribute == 0xFFFFFFFF) break;
		//        if (attribute->Length < 3) break;
		//        if (AttributeOffset + attribute->Length > bufLength) break;

		//        /* Extract the referenced Inode. If it's the same as the calling Inode then ignore
		//           (if we don't ignore then the program will loop forever, because for some
		//           reason the info in the calling Inode is duplicated here...). */
		//        UInt64 RefInode = ((UInt64)attribute->FileReferenceNumber.InodeNumberHighPart << 32) + attribute->FileReferenceNumber.InodeNumberLowPart;
		//        if (RefInode == node.NodeIndex)
		//            continue;

		//        /* Extract the streamname. I don't know why AttributeLists can have names, and
		//           the name is not used further down. It is only extracted for debugging purposes.
		//           */
		//        string streamName;
		//        if (attribute->NameLength > 0)
		//            streamName = new string((char*)((UInt64)ptr + AttributeOffset + attribute->NameOffset), 0, attribute->NameLength);

		//        /* Find the fragment in the MFT that contains the referenced Inode. */
		//        UInt64 Vcn = 0;
		//        UInt64 RealVcn = 0;
		//        UInt64 RefInodeVcn = (RefInode * _diskInfo.BytesPerMftRecord) / (UInt64)(_diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);

		//        Stream dataStream = null;
		//        foreach (Stream stream in mftNode.Streams)
		//            if (stream.Type == AttributeType.AttributeData)
		//            {
		//                dataStream = stream;
		//                break;
		//            }

		//        Fragment? fragment = null;
		//        for (int i = 0; i < dataStream.Fragments.Count; ++i)
		//        {
		//            fragment = dataStream.Fragments[i];

		//            if (fragment.Value.Lcn != VIRTUALFRAGMENT)
		//            {
		//                if ((RefInodeVcn >= RealVcn) && (RefInodeVcn < RealVcn + fragment.Value.NextVcn - Vcn))
		//                    break;

		//                RealVcn = RealVcn + fragment.Value.NextVcn - Vcn;
		//            }

		//            Vcn = fragment.Value.NextVcn;
		//        }

		//        if (fragment == null)
		//            throw new Exception("Error: Inode %I64u is an extension of Inode %I64u, but does not exist (outside the MFT).");

		//        /* Fetch the record of the referenced Inode from disk. */
		//        byte[] buffer = new byte[_diskInfo.BytesPerMftRecord];

		//        NativeOverlapped overlapped =
		//            new NativeOverlapped(
		//                fragment.Value.Lcn - RealVcn * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster + RefInode * _diskInfo.BytesPerMftRecord
		//                );

		//        fixed (byte* bufPtr = buffer)
		//        {
		//            uint read;
		//            bool result =
		//                ReadFile(
		//                    _volumeHandle,
		//                    (IntPtr)bufPtr,
		//                    (UInt32)_diskInfo.BytesPerMftRecord,
		//                    out read,
		//                    ref overlapped
		//                    );

		//            if (!result)
		//                throw new Exception("error reading disk");

		//            /* Fixup the raw data. */
		//            FixupRawMftdata(bufPtr, _diskInfo.BytesPerMftRecord);

		//            /* If the Inode is not in use then skip. */
		//            FileRecordHeader* fileRecordHeader = (FileRecordHeader*)bufPtr;
		//            if ((fileRecordHeader->Flags & 1) != 1)
		//                continue;

		//            ///* If the BaseInode inside the Inode is not the same as the calling Inode then
		//            //   skip. */
		//            UInt64 baseInode = ((UInt64)fileRecordHeader->BaseFileRecord.InodeNumberHighPart << 32) + fileRecordHeader->BaseFileRecord.InodeNumberLowPart;
		//            if (node.NodeIndex != baseInode)
		//                continue;

		//            ///* Process the list of attributes in the Inode, by recursively calling the
		//            //   ProcessAttributes() subroutine. */
		//            ProcessAttributes(
		//                node,
		//                bufPtr + fileRecordHeader->AttributeOffset,
		//                _diskInfo.BytesPerMftRecord - fileRecordHeader->AttributeOffset,
		//                attribute->Instance,
		//                depth + 1
		//                );
		//        }
		//    }
		//}

		/// <summary>
		/// Process fragments for streams
		/// </summary>
		private unsafe void ProcessFragments(
			ref Node node,
			Stream stream,
			byte* runData,
			UInt32 runDataLength,
			UInt64 StartingVcn)
		{
			if (runData == null)
				return;

			/* Walk through the RunData and add the extents. */
			uint index = 0;
			Int64 lcn = 0;
			Int64 vcn = (Int64)StartingVcn;
			int runOffsetSize = 0;
			int runLengthSize = 0;

			while (runData[index] != 0)
			{
				/* Decode the RunData and calculate the next Lcn. */
				runLengthSize = (runData[index] & 0x0F);
				runOffsetSize = ((runData[index] & 0xF0) >> 4);

				if (++index >= runDataLength)
					throw new Exception("Error: datarun is longer than buffer, the MFT may be corrupt.");

				Int64 runLength = 
					ProcessRunLength(runData, runDataLength, runLengthSize, ref index);

				Int64 runOffset =
					ProcessRunOffset(runData, runDataLength, runOffsetSize, ref index);
			 
				lcn += runOffset;
				vcn += runLength;

				/* Add the size of the fragment to the total number of clusters.
				   There are two kinds of fragments: real and virtual. The latter do not
				   occupy clusters on disk, but are information used by compressed
				   and sparse files. */
				if (runOffset != 0)
					stream.Clusters += (UInt64)runLength;

				stream.Fragments.Add(
					new Fragment(
						runOffset == 0 ? VIRTUALFRAGMENT : (UInt64)lcn,
						(UInt64)vcn
					)
				);
			}
		}
		
		/// <summary>
		/// Process an actual MFT record from the buffer
		/// </summary>
		/// <param name="baseRecord">
		/// The record these attributes belong to if this is an extension record, otherwise all zero.
		/// </param>
		private unsafe bool ProcessMftRecord(byte* buffer, UInt64 length, UInt32 nodeIndex, out Node node, out INodeReference baseRecord, List<Stream> streams, bool isMftNode)
		{
			node = new Node();
			baseRecord = new INodeReference();

			FileRecordHeader* ntfsFileRecordHeader = (FileRecordHeader*)buffer;

			if (ntfsFileRecordHeader->RecordHeader.Type != RecordType.File)
				return false;

			//the inode is not in use
			if ((ntfsFileRecordHeader->Flags & 1) != 1)
				return false;

			baseRecord = ntfsFileRecordHeader->BaseFileRecord;

			if (baseRecord.InodeNumberHighPart > 0)
				throw new NotSupportedException("48 bits inode are not supported to reduce memory footprint.");

			if (ntfsFileRecordHeader->AttributeOffset >= length)
				throw new Exception("Error: attributes in Inode %I64u are outside the FILE record, the MFT may be corrupt.");

			if (ntfsFileRecordHeader->BytesInUse > length)
				throw new Exception("Error: in Inode %I64u the record is bigger than the size of the buffer, the MFT may be corrupt.");

			//make the file appear in the rootdirectory by default
			node.ParentNodeIndex = ROOTDIRECTORY;
			
			if ((ntfsFileRecordHeader->Flags & 2) == 2)
				node.Attributes |= Attributes.Directory;

			ProcessAttributes(ref node, nodeIndex, buffer + ntfsFileRecordHeader->AttributeOffset, length - ntfsFileRecordHeader->AttributeOffset, 65535, 0, streams, isMftNode);

			return true;
		}

		/// <summary>
		/// Add the attributes found in an extension record to the file they belong to
		/// </summary>
		private void MergeExtensionRecord(ref Node node, ExtensionRecord extension)
		{
			Node other = extension.Node;

			if (other.NameIndex != 0 &&
				(node.NameIndex == 0 || (node.NameType == DOSNAME && other.NameType != DOSNAME)))
			{
				node.NameIndex = other.NameIndex;
				node.NameType = other.NameType;
				node.ParentNodeIndex = other.ParentNodeIndex;
			}

			if (other.Size != 0)
				node.Size = other.Size;

			if (extension.Streams == null || extension.Streams.Count == 0)
				return;

			List<Stream> streams = new List<Stream>(_streams[extension.BaseNodeIndex]);
			foreach (Stream part in extension.Streams)
			{
				Stream stream = SearchStream(streams, part.Type, part.NameIndex);
				if (stream == null)
				{
					streams.Add(part);
					continue;
				}

				if (stream.Size == 0)
					stream.Size = part.Size;

				stream.Clusters += part.Clusters;

				//the parts of a stream aren't necessarily found in order
				stream.Fragments.AddRange(part.Fragments);
				stream.Fragments.Sort((a, b) => a.NextVcn.CompareTo(b.NextVcn));
			}

			_streams[extension.BaseNodeIndex] = streams.ToArray();
		}

		/// <summary>
		/// Begin the process of interpreting MFT data
		/// </summary>
		private unsafe Node[] ProcessMft()
		{
			OnDiagnosticMessage("Information", "Starting MFT processing");

			//64 KB seems to be optimal for Windows XP, Vista is happier with 256KB...
			uint bufferSize =
				(Environment.OSVersion.Version.Major >= 6 ? 256u : 64u) * 1024;

			// Only log buffer size if verbose enabled
			if (EnableVerboseDiagnostics)
			{
				OnDiagnosticMessage("Debug", "Using buffer size: {0} KB", bufferSize / 1024);
			}

			byte[] data = new byte[bufferSize];

			fixed (byte* buffer = data)
			{
				// Calculate the actual read size - must be a multiple of sector size for 4K drives
				// Note: mftReadSize is at most MAX_SUPPORTED_SECTOR_SIZE (8KB), which is much less than bufferSize (64KB+)
				UInt64 mftReadSize = GetAlignedReadSize(_diskInfo.BytesPerMftRecord);
				
				//Read the $MFT record from disk into memory, which is always the first record in the MFT. 
				ReadFile(buffer, mftReadSize, _diskInfo.MftStartLcn * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);

				//Fixup the raw data from disk. This will also test if it's a valid $MFT record.
				// Note: We only process the actual MFT record size, not the full read size
				FixupRawMftdata(buffer, mftReadSize);

				List<Stream> mftStreams = new List<Stream>();

				if ((_retrieveMode & RetrieveMode.StandardInformations) == RetrieveMode.StandardInformations)
					_standardInformations = new StandardInformation[1]; //allocate some space for $MFT record

				Node mftNode;
				INodeReference baseRecord;
				if (!ProcessMftRecord(buffer, _diskInfo.BytesPerMftRecord, 0, out mftNode, out baseRecord, mftStreams, true))
					throw new Exception("Can't interpret Mft Record");

				Stream dataStream = SearchStream(mftStreams, AttributeType.AttributeData);

				// Calculate maxInode directly from data stream size
				var maxInode = (UInt32)(dataStream.Size / _diskInfo.BytesPerMftRecord);

				Node[] nodes = new Node[maxInode];
				nodes[0] = mftNode;

				if ((_retrieveMode & RetrieveMode.StandardInformations) == RetrieveMode.StandardInformations)
				{
					StandardInformation mftRecordInformation = _standardInformations[0];
					_standardInformations = new StandardInformation[maxInode];
					_standardInformations[0] = mftRecordInformation;
				}

				if ((_retrieveMode & RetrieveMode.Streams) == RetrieveMode.Streams)
					_streams = new Stream[maxInode][];

				//an extension record can be found before its base record, so they are merged at the end
				List<ExtensionRecord> extensionRecords = new List<ExtensionRecord>();
				UInt16[] sequenceNumbers = new UInt16[maxInode];

				/* Read and process all the records in the MFT. The records are read into a
				   buffer and then given one by one to the InterpretMftRecord() subroutine. */

				UInt64 BlockStart = 0, BlockEnd = 0;
				UInt64 RealVcn = 0, Vcn = 0;

				Stopwatch stopwatch = new Stopwatch();
				stopwatch.Start();

				ulong totalBytesRead = 0;
				uint skippedRecords = 0;
				int fragmentIndex = 0;
				int fragmentCount = dataStream.Fragments.Count;
				for (UInt32 nodeIndex = 1; nodeIndex < maxInode; nodeIndex++)
				{
					if (nodeIndex >= BlockEnd)
					{
						if (!ReadNextChunk(
								buffer,
								bufferSize, 
								nodeIndex, 
								fragmentIndex,
								dataStream, 
								ref BlockStart, 
								ref BlockEnd, 
								ref Vcn, 
								ref RealVcn))
						{
							OnDiagnosticMessage("Warning", "Only {0} of {1} MFT records could be located, some files will be missing",
								nodeIndex, maxInode);
							break;
						}

						totalBytesRead += (BlockEnd - BlockStart) * _diskInfo.BytesPerMftRecord;
					}

					try
					{
						FixupRawMftdata(
								buffer + (nodeIndex - BlockStart) * _diskInfo.BytesPerMftRecord,
								_diskInfo.BytesPerMftRecord
							);

						List<Stream> streams = null;
						if ((_retrieveMode & RetrieveMode.Streams) == RetrieveMode.Streams)
							streams = new List<Stream>();

						Node newNode;
						if (!ProcessMftRecord(
								buffer + (nodeIndex - BlockStart) * _diskInfo.BytesPerMftRecord,
								_diskInfo.BytesPerMftRecord,
								nodeIndex,
								out newNode,
								out baseRecord,
								streams,
								false))
							continue;

						if (baseRecord.InodeNumberLowPart != 0 || baseRecord.SequenceNumber != 0)
						{
							extensionRecords.Add(
								new ExtensionRecord
								{
									BaseNodeIndex = baseRecord.InodeNumberLowPart,
									BaseSequenceNumber = baseRecord.SequenceNumber,
									Node = newNode,
									Streams = streams
								});
							continue;
						}

						nodes[nodeIndex] = newNode;
						sequenceNumbers[nodeIndex] =
							((FileRecordHeader*)(buffer + (nodeIndex - BlockStart) * _diskInfo.BytesPerMftRecord))->SequenceNumber;

						if (streams != null)
							_streams[nodeIndex] = streams.ToArray();
					}
					catch (Exception)
					{
						// Skip invalid MFT records
						++skippedRecords;
						continue;
					}
				}

				if (skippedRecords > 0)
					OnDiagnosticMessage("Warning", "{0} MFT record(s) skipped because they are invalid, some files may be missing", skippedRecords);

				foreach (ExtensionRecord extension in extensionRecords)
					//the sequence number differs if the base record was since reused for another file
					if (extension.BaseNodeIndex < maxInode &&
						extension.BaseSequenceNumber == sequenceNumbers[extension.BaseNodeIndex])
						MergeExtensionRecord(ref nodes[extension.BaseNodeIndex], extension);

				stopwatch.Stop();

				Trace.WriteLine(
					string.Format(
						"{0:F3} MB of volume metadata has been read in {1:F3} s at {2:F3} MB/s", 
						(float)totalBytesRead / (1024*1024),
						(float)stopwatch.Elapsed.TotalSeconds,
						((float)totalBytesRead / (1024*1024)) / stopwatch.Elapsed.TotalSeconds
					)
				);

				OnDiagnosticMessage("Information", "MFT processing complete - {0} nodes processed", maxInode);

				return nodes;
			}
		}

		#endregion
	}
}
