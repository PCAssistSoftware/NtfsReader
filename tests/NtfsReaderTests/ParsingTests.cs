using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.IO.Filesystem.Ntfs;
using System.Linq;
using System.Security.Principal;
using static NtfsReaderTests.NtfsImage;

namespace NtfsReaderTests
{
	/// <summary>
	/// Parse a small NTFS image, no administrator rights needed.
	/// </summary>
	[TestClass]
	public class ParsingTests
	{
		private const uint Data = 0x80;

		private static INode Find(NtfsReader reader, string path)
		{
			return reader.GetNodes("C:\\").Single(n => n.FullName == path);
		}

		[TestMethod]
		public void Nodes_KeepTheirOwnPathAndDates()
		{
			var date = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
			var image = new NtfsImage();
			// leave gaps between the records, as on any real volume
			image.Add(30, true, FileName("Folder", Root));
			image.Add(40, false, Dates(date, date.AddDays(1), date.AddDays(2)), FileName("big.bin", 30), NonResident(Data, "", 5000));
			image.Add(50, false, FileName("tiny.txt", Root), Resident(Data, "", new byte[7]));
			var reader = image.Read();

			foreach (var nodes in new[] { reader.GetNodes("C:\\"), reader.GetAllNodes() })
			{
				CollectionAssert.AreEquivalent(
					new[] { "C:\\.", "C:\\Folder", "C:\\Folder\\big.bin", "C:\\tiny.txt" },
					nodes.Select(n => n.FullName).ToArray());

				var big = nodes.Single(n => n.Name == "big.bin");
				Assert.AreEqual("C:\\Folder\\big.bin", big.FullName);
				Assert.AreEqual(40u, big.NodeIndex);
				Assert.AreEqual(5000ul, big.Size);
				Assert.AreEqual(date, big.CreationTime);
				Assert.AreEqual(date.AddDays(1), big.LastChangeTime);
				Assert.AreEqual(date.AddDays(2), big.LastAccessTime);
				Assert.AreEqual(5000ul, big.Streams.Single().Size);
			}

			Assert.AreEqual("big.bin", reader.GetNodes("C:\\Folder\\").Single().Name);
		}

		[DataTestMethod]
		[DataRow(RetrieveMode.All)]
		[DataRow(RetrieveMode.Minimal)]
		public void Size_IgnoresAlternateStreams(RetrieveMode mode)
		{
			var zone = Resident(Data, "Zone.Identifier", new byte[26]);
			var image = new NtfsImage();
			image.Add(30, false, FileName("small.txt", Root), Resident(Data, "", new byte[100]), zone);
			image.Add(31, false, FileName("large.zip", Root), NonResident(Data, "", 1000000), zone);
			image.Add(32, false, FileName("bigstream.txt", Root), Resident(Data, "", new byte[100]), NonResident(Data, "extra", 9000));
			image.Add(33, false, FileName("empty.txt", Root), Resident(Data, "", new byte[0]), NonResident(Data, "extra", 9000));
			var reader = image.Read(mode);

			Assert.AreEqual(100ul, Find(reader, "C:\\small.txt").Size);
			Assert.AreEqual(1000000ul, Find(reader, "C:\\large.zip").Size);
			Assert.AreEqual(100ul, Find(reader, "C:\\bigstream.txt").Size);
			Assert.AreEqual(0ul, Find(reader, "C:\\empty.txt").Size);
		}

		[TestMethod]
		public void Size_OfDirectoryDoesNotIncludeItsIndex()
		{
			var image = new NtfsImage();
			image.Add(30, true, FileName("Folder", Root), NonResident(0xA0, "$I30", 8192));

			Assert.AreEqual(0ul, Find(image.Read(), "C:\\Folder").Size);
		}

		[DataTestMethod]
		[DataRow(RetrieveMode.All, 40u, 20u)]     // extension records after the base record
		[DataRow(RetrieveMode.All, 20u, 40u)]     // extension records before the base record
		[DataRow(RetrieveMode.Minimal, 40u, 20u)]
		[DataRow(RetrieveMode.Minimal, 20u, 40u)]
		public void ExtensionRecords_AreMergedIntoTheirFile(RetrieveMode mode, uint first, uint baseIndex)
		{
			var image = new NtfsImage();
			image.Add(baseIndex, false, FileName("disk.vhdx", Root));
			// extents stored out of order on purpose
			image.AddExtension(first, baseIndex, NonResident(Data, "", 0, 10, 700, 5));
			image.AddExtension(first + 1, baseIndex, NonResident(Data, "", 50000000000, 0, 500, 10));
			var reader = image.Read(mode);

			var node = Find(reader, "C:\\disk.vhdx");
			Assert.AreEqual(50000000000ul, node.Size);
			Assert.AreEqual(baseIndex, node.NodeIndex);
			Assert.AreEqual(2, reader.GetNodes("C:\\").Count, "extension records must not be listed as files");

			if (mode == RetrieveMode.All)
			{
				var stream = node.Streams.Single();
				Assert.AreEqual(50000000000ul, stream.Size);
				CollectionAssert.AreEqual(new[] { 10ul, 15ul }, stream.Fragments.Select(f => f.NextVcn).ToArray());
				CollectionAssert.AreEqual(new[] { 500ul, 700ul }, stream.Fragments.Select(f => f.Lcn).ToArray());
			}
		}

		[TestMethod]
		public void ExtensionRecords_CanHoldTheName()
		{
			var image = new NtfsImage();
			image.Add(30, false, Resident(Data, "", new byte[10]));
			image.AddExtension(31, 30, FileName("linked.dll", Root));

			Assert.AreEqual(10ul, Find(image.Read(), "C:\\linked.dll").Size);
		}

		[TestMethod]
		public void ExtensionRecords_OfAReusedRecordAreIgnored()
		{
			var image = new NtfsImage();
			image.Add(30, false, FileName("new.txt", Root), Resident(Data, "", new byte[10]));
			image.AddStaleExtension(31, 30, NonResident(Data, "", 999999));

			Assert.AreEqual(10ul, Find(image.Read(), "C:\\new.txt").Size);
		}

		[TestMethod]
		public void HardLinks_UseTheNameAndParentOfTheSameLink()
		{
			var image = new NtfsImage();
			image.Add(30, true, FileName("A", Root));
			image.Add(31, true, FileName("B", Root));
			image.Add(32, false, FileName("one.dll", 30), FileName("two.dll", 31), Resident(Data, "", new byte[10]));

			var path = image.Read().GetNodes("C:\\").Single(n => n.NodeIndex == 32).FullName;
			CollectionAssert.Contains(new[] { "C:\\A\\one.dll", "C:\\B\\two.dll" }, path);
		}

		[TestMethod]
		public void IncompleteRead_FailsInsteadOfLosingFiles()
		{
			var image = new NtfsImage { MissingBytes = 16384 };
			image.Add(60, false, FileName("lost.txt", Root), Resident(Data, "", new byte[10]));

			Assert.ThrowsException<Exception>(() => image.Read());
		}

		[TestMethod]
		public void RecordsAfterTheInitializedPartOfTheMft_AreIgnored()
		{
			// can be left over from before the drive was formatted
			var image = new NtfsImage(64, 48);
			image.Add(30, false, FileName("real.txt", Root), Resident(Data, "", new byte[10]));
			image.Add(50, false, FileName("ghost.txt", Root), Resident(Data, "", new byte[10]));
			var names = image.Read().GetNodes("C:\\").Select(n => n.Name).ToArray();

			CollectionAssert.Contains(names, "real.txt");
			CollectionAssert.DoesNotContain(names, "ghost.txt");
		}

		[TestMethod]
		public void DamagedRecords_AreReported()
		{
			var image = new NtfsImage();
			image.Add(30, false, FileName("fine.txt", Root), Resident(Data, "", new byte[10]));
			image.Add(31, false, FileName("bad.txt", Root), Resident(Data, "", new byte[10]));
			image.Damage(31);

			var warnings = new System.Collections.Generic.List<string>();
			EventHandler<NtfsReader.DiagnosticEventArgs> handler = (s, e) => { if (e.Level == "Warning") warnings.Add(e.Message); };
			NtfsReader.DiagnosticMessage += handler;
			try
			{
				Assert.AreEqual(10ul, Find(image.Read(), "C:\\fine.txt").Size);
			}
			finally
			{
				NtfsReader.DiagnosticMessage -= handler;
			}
			Assert.AreEqual(1, warnings.Count(w => w.StartsWith("1 MFT record")), string.Join("; ", warnings));
		}

		[TestMethod]
		public void LongName_IsPreferredToDosName()
		{
			var image = new NtfsImage();
			image.Add(30, false, FileName("LONGNA~1.TXT", Root, 2), FileName("Long name.txt", Root, 1));
			image.Add(31, false, FileName("Other name.txt", Root, 1), FileName("OTHERN~1.TXT", Root, 2));
			var names = image.Read().GetNodes("C:\\").Select(n => n.Name).ToArray();

			CollectionAssert.Contains(names, "Long name.txt");
			CollectionAssert.Contains(names, "Other name.txt");
		}

		/// <summary>
		/// Compare a scan of the system drive with what Windows reports. Needs administrator rights.
		/// </summary>
		[TestMethod]
		public void RealVolume_MatchesWindows()
		{
			if (!OperatingSystem.IsWindows() ||
				!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
				Assert.Inconclusive("Run as administrator to compare against a real drive.");

			var root = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
			var files = new NtfsReader(new DriveInfo(root.Substring(0, 3)), RetrieveMode.All)
				.GetNodes(root)
				.Where(n => (n.Attributes & Attributes.Directory) == 0)
				.ToList();

			int step = Math.Max(1, files.Count / 20000), total = 0, missing = 0, wrongSize = 0;
			for (int i = 0; i < files.Count; i += step)
			{
				total++;
				var info = new FileInfo(files[i].FullName);
				if (!info.Exists)
					missing++;
				else if ((ulong)info.Length != files[i].Size)
				{
					if (wrongSize++ < 20)
						Console.WriteLine("{0}: scan={1} Windows={2}", info.FullName, files[i].Size, info.Length);
				}
			}

			Console.WriteLine("{0} files compared, {1} missing, {2} with a different size", total, missing, wrongSize);
			Assert.IsTrue(total > 1000, "Too few files were found");
			// files in use can legitimately change between the scan and the check
			Assert.IsTrue(missing + wrongSize < total / 100, "Over 1% of files don't match, see the output");
		}
	}
}
