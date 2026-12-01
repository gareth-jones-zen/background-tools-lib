using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Decks;

/// <summary>What became of a picture on a slide when the deck was read with <see cref="DeckOptions.Pictures"/>.</summary>
public enum PictureOutcome
{
    /// <summary>Pulled out: written once as <see cref="DeckPicture.FileName"/>, and linked from its slide.</summary>
    Extracted,

    /// <summary>Smaller than <see cref="DeckOptions.MinPictureSide"/> on both sides (an icon, a bullet, a logo): skipped.</summary>
    Small,

    /// <summary>Not PNG, JPEG or GIF (EMF, WMF, TIFF, SVG...), which a reader such as Claude can't open: not taken.</summary>
    Unsupported,

    /// <summary>One of the largest when the deck's pictures came to more than <see cref="DeckOptions.MaxPictureBytes"/>.</summary>
    LeftOut,

    /// <summary>Linked rather than embedded, or its part is missing or can't be read.</summary>
    Missing,
}

/// <summary>A picture on a slide: the slide, its number among the pictures taken on that slide (in reading order; 0
/// for one not taken), what became of it, its format ("PNG", "EMF"...), the file it was or would have been written
/// as ("slide-07-1.png"; the same image on several slides shares the first one's file; empty for one not taken), its
/// size in bytes, its size in pixels (0 when not known) and its alt text.</summary>
public sealed record DeckPicture(int Slide, int Number, PictureOutcome Outcome, string Format, string FileName, long Bytes, int Width, int Height, string Alt);

/// <summary>A picture file to write beside the markdown: its name and its bytes, as they were in the deck.</summary>
public sealed record PictureFile(string Name, byte[] Data);

/// <summary>Pulls out a deck's pictures: each p:pic's r:embed, resolved through its slide's relationships to the part
/// in ppt/media. Only what's placed on slides (layouts and masters, with their logos and backgrounds, are never
/// read). The format comes from the file's first bytes and the size in pixels from its header, so nothing outside the
/// zip and the BCL is needed (no System.Drawing: it runs under Native AOT).</summary>
internal static class PictureExtraction
{
    private sealed record Media(string Key, string Format, long Length, byte[]? Data, int Width, int Height, bool Missing = false);

    public static (List<Slide> Slides, List<PictureFile> Files, List<DeckPicture> LeftOut) Run(
        IReadOnlyList<Slide> slides, Func<string, ZipArchiveEntry?> entry, DeckOptions options)
    {
        var media = new Dictionary<string, Media>(StringComparer.OrdinalIgnoreCase);
        var pictures = new Dictionary<(int Slide, int Block), (DeckPicture Picture, Media? Media)>();
        for (var s = 0; s < slides.Count; s++)
        {
            var number = 0;
            var slide = slides[s];
            for (var i = 0; i < slide.Blocks.Count; i++)
            {
                var block = slide.Blocks[i];
                if (block.Kind != "image")
                    continue;
                Media? m = null;
                if (block.Media is { } path)
                {
                    if (!media.TryGetValue(path, out m))
                        media[path] = m = Read(entry(path), path, options);
                }
                DeckPicture picture;
                if (m is null || m.Missing)
                    picture = new DeckPicture(slide.Number, 0, PictureOutcome.Missing, m?.Format ?? "", "", 0, 0, 0, block.Alt);
                else if (!Supported(m.Format))
                    picture = new DeckPicture(slide.Number, 0, PictureOutcome.Unsupported, m.Format, "", m.Length, m.Width, m.Height, block.Alt);
                else if (m.Width > 0 && m.Height > 0 && m.Width < options.MinPictureSide && m.Height < options.MinPictureSide)
                    picture = new DeckPicture(slide.Number, 0, PictureOutcome.Small, m.Format, "", m.Length, m.Width, m.Height, block.Alt);
                else
                    picture = new DeckPicture(slide.Number, ++number, PictureOutcome.Extracted, m.Format, "", m.Length, m.Width, m.Height, block.Alt);
                pictures[(s, i)] = (picture, m);
            }
        }

        // Each image once: the first slide it's on (in the deck's order) names it, and every other use links to that.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var unique = new List<(string Key, Media Media, DeckPicture First)>();
        foreach (var (_, (picture, m)) in pictures.OrderBy(p => p.Key.Slide).ThenBy(p => p.Key.Block))
        {
            if (picture.Outcome != PictureOutcome.Extracted || names.ContainsKey(m!.Key))
                continue;
            names[m.Key] = string.Create(CultureInfo.InvariantCulture, $"slide-{picture.Slide:00}-{picture.Number}.{Extension(m.Format)}");
            unique.Add((m.Key, m, picture));
        }

        // The size cap: past it, the largest are left out (the later of two the same size), until the rest fit.
        var total = unique.Sum(u => u.Media.Length);
        var leftOut = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, m, _) in unique.Select((u, index) => (u, index)).OrderByDescending(x => x.u.Media.Length).ThenByDescending(x => x.index).Select(x => x.u))
        {
            if (total <= options.MaxPictureBytes)
                break;
            leftOut.Add(key);
            total -= m.Length;
        }

        var result = new List<Slide>(slides.Count);
        for (var s = 0; s < slides.Count; s++)
        {
            var slide = slides[s];
            var blocks = new List<SlideBlock>(slide.Blocks.Count);
            for (var i = 0; i < slide.Blocks.Count; i++)
            {
                if (!pictures.TryGetValue((s, i), out var found))
                {
                    blocks.Add(slide.Blocks[i]);
                    continue;
                }
                var (picture, m) = found;
                if (picture.Outcome == PictureOutcome.Extracted)
                {
                    picture = picture with
                    {
                        FileName = names[m!.Key],
                        Outcome = leftOut.Contains(m.Key) ? PictureOutcome.LeftOut : PictureOutcome.Extracted,
                    };
                }
                blocks.Add(slide.Blocks[i] with { Picture = picture });
            }
            result.Add(slide with { Blocks = blocks });
        }

        var files = unique.Where(u => !leftOut.Contains(u.Key)).Select(u => new PictureFile(names[u.Key], u.Media.Data!)).ToList();
        var left = unique.Where(u => leftOut.Contains(u.Key)).OrderByDescending(u => u.Media.Length)
            .Select(u => u.First with { FileName = names[u.Key], Outcome = PictureOutcome.LeftOut }).ToList();
        return (result, files, left);
    }

    private static bool Supported(string format) => format is "PNG" or "JPEG" or "GIF";

    private static string Extension(string format) => format switch
    {
        "PNG" => "png",
        "JPEG" => "jpg",
        _ => "gif",
    };

    /// <summary>A media part: its format from its first bytes, and for PNG, JPEG and GIF its bytes, hash and size in
    /// pixels. One bigger than the whole cap isn't read (it's left out anyway); one that can't be read is missing.</summary>
    private static Media Read(ZipArchiveEntry? entry, string path, DeckOptions options)
    {
        if (entry is null)
            return new Media(path, "", 0, null, 0, 0, Missing: true);
        try
        {
            using var stream = entry.Open();
            var header = new byte[64];
            var got = 0;
            while (got < header.Length && stream.Read(header, got, header.Length - got) is var n and > 0)
                got += n;
            var format = ImageHeader.Format(header.AsSpan(0, got), path);
            if (!Supported(format) || entry.Length > options.MaxPictureBytes)
                return new Media("part:" + path, format, entry.Length, null, 0, 0);
            using var all = new MemoryStream();
            all.Write(header, 0, got);
            stream.CopyTo(all);
            var data = all.ToArray();
            var (width, height) = ImageHeader.Size(format, data);
            return new Media(Convert.ToHexString(SHA256.HashData(data)), format, data.Length, data, width, height);
        }
        catch (InvalidDataException)
        {
            return new Media(path, "", 0, null, 0, 0, Missing: true);
        }
        catch (IOException)
        {
            return new Media(path, "", 0, null, 0, 0, Missing: true);
        }
    }
}

/// <summary>An image's format and size in pixels from its own bytes, without decoding it.</summary>
internal static class ImageHeader
{
    /// <summary>"PNG", "JPEG", "GIF", "EMF", "WMF", "TIFF", "BMP" or "SVG" from the first bytes; otherwise the part's
    /// extension in capitals ("WDP"), or "unknown".</summary>
    public static string Format(ReadOnlySpan<byte> d, string path)
    {
        if (d.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return "PNG";
        if (d.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return "JPEG";
        if (d.StartsWith("GIF87a"u8) || d.StartsWith("GIF89a"u8))
            return "GIF";
        if (d.Length >= 44 && d.StartsWith((ReadOnlySpan<byte>)[0x01, 0x00, 0x00, 0x00]) && d[40..44].SequenceEqual(" EMF"u8))
            return "EMF";
        if (d.StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]) || d.StartsWith((ReadOnlySpan<byte>)[0x01, 0x00, 0x09, 0x00]) || d.StartsWith((ReadOnlySpan<byte>)[0x02, 0x00, 0x09, 0x00]))
            return "WMF";
        if (d.StartsWith("II*\0"u8) || d.StartsWith("MM\0*"u8))
            return "TIFF";
        if (d.StartsWith("BM"u8))
            return "BMP";
        var extension = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        if (extension == "SVG" || d.TrimStart((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF, 0x20, 0x09, 0x0D, 0x0A]).StartsWith("<"u8))
            return "SVG";
        return extension.Length > 0 ? extension : "unknown";
    }

    /// <summary>Width and height in pixels from a PNG's IHDR, a GIF's screen descriptor or a JPEG's start-of-frame;
    /// (0, 0) when the header can't be read.</summary>
    public static (int Width, int Height) Size(string format, ReadOnlySpan<byte> d)
    {
        switch (format)
        {
            case "PNG" when d.Length >= 24:
                return (BigEndian32(d[16..]), BigEndian32(d[20..]));
            case "GIF" when d.Length >= 10:
                return (d[6] | d[7] << 8, d[8] | d[9] << 8);
            case "JPEG":
                var i = 2;
                while (i + 8 < d.Length)
                {
                    if (d[i] != 0xFF)
                    {
                        i++;
                        continue;
                    }
                    var marker = d[i + 1];
                    if (marker == 0xFF || marker == 0x01 || marker is >= 0xD0 and <= 0xD8)
                    {
                        i += marker == 0xFF ? 1 : 2;
                        continue;
                    }
                    if (marker is 0xD9 or 0xDA)
                        break;
                    if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                        return (d[i + 7] << 8 | d[i + 8], d[i + 5] << 8 | d[i + 6]);
                    i += 2 + (d[i + 2] << 8 | d[i + 3]);
                }
                return (0, 0);
            default:
                return (0, 0);
        }
    }

    private static int BigEndian32(ReadOnlySpan<byte> d)
    {
        var value = (uint)(d[0] << 24 | d[1] << 16 | d[2] << 8 | d[3]);
        return value > int.MaxValue ? int.MaxValue : (int)value;
    }
}
