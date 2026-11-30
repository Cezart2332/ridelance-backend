using System.IO.Compression;

namespace Application.Accounting.Anaf;

/// <summary>XML-urile de factură dintr-un fișier încărcat: unul singur sau o arhivă ZIP (export Oblio, SPV).</summary>
internal static class EFacturaArchive
{
    private const int MaxEntries = 5000;
    private const int MaxXmlBytes = 2 * 1024 * 1024;

    /// <summary>Cât se despachetează cel mult dintr-un fișier încărcat, oricât de mic ar fi arhivat.</summary>
    private const long MaxTotalBytes = 200L * 1024 * 1024;

    public static IReadOnlyList<byte[]> Xmls(string fileName, byte[] content)
    {
        if (fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        {
            return content.Length <= MaxXmlBytes ? [content] : [];
        }

        var found = new List<byte[]>();
        long total = 0;
        Collect(content, 0, found, ref total);
        return found;
    }

    /// <summary>Forma păstrată pentru toate facturile: arhiva, ca de la ANAF.</summary>
    public static byte[] Wrap(byte[] xml)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("factura.xml").Open();
            entry.Write(xml);
        }

        return buffer.ToArray();
    }

    /// <summary>Arhivele din arhivă se deschid o singură dată: așa exportă SPV mai multe facturi odată.</summary>
    private static void Collect(byte[] zip, int depth, List<byte[]> found, ref long total)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            foreach (ZipArchiveEntry entry in archive.Entries.Take(MaxEntries))
            {
                bool xml = entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                    !entry.Name.StartsWith("semnatura", StringComparison.OrdinalIgnoreCase);
                bool nested = depth == 0 && entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                if (!xml && !nested || found.Count >= MaxEntries || Read(entry, ref total) is not { } bytes)
                {
                    continue;
                }

                if (xml)
                {
                    found.Add(bytes);
                }
                else
                {
                    Collect(bytes, depth + 1, found, ref total);
                }
            }
        }
        catch (InvalidDataException)
        {
            // Nu e o arhivă: fișierul nu aduce nicio factură.
        }
    }

    /// <summary>Conținutul, citit cu limită (dimensiunea declarată în arhivă poate minți); <c>null</c> dacă o depășește.</summary>
    private static byte[]? Read(ZipArchiveEntry entry, ref long total)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (buffer.Length + read > MaxXmlBytes || total > MaxTotalBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
