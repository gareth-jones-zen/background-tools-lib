using static Decks.Tests.PptxBuilder;

namespace Decks.Tests;

public class PictureTests
{
    private static readonly DeckOptions On = new() { Pictures = true };

    private static string Markdown(Deck deck, string folder = "deck-assets", bool pdfPages = false) =>
        DeckMarkdown.Write(deck, new DeckMarkdownOptions { PicturesFolder = folder, PdfPages = pdfPages });

    [Fact]
    public void Png_and_jpeg_are_pulled_out_named_by_slide_and_linked_where_they_sit()
    {
        var png = Png(800, 600);
        var jpeg = Jpeg(1024, 768);
        var deck = Deck.Read(new PptxBuilder()
            .Media("image1.png", png).Media("image2.jpeg", jpeg)
            .Slide(Title("Architecture") + Text(100, 1000, "Before the picture") + PictureOf(100, 2000, "image1.png", "Network diagram"))
            .Slide(Title("Screenshot") + PictureOf(100, 1000, "image2.jpeg"))
            .Build(), On);

        Assert.Equal(["slide-01-1.png", "slide-02-1.jpg"], deck.Pictures.Select(p => p.Name));
        Assert.Equal(png, deck.Pictures[0].Data);
        Assert.Equal(jpeg, deck.Pictures[1].Data);
        var md = Markdown(deck);
        Assert.Contains("Before the picture\n\n![Slide 1, picture 1: Network diagram](deck-assets/slide-01-1.png)\n", md);
        // A picture-only slide reads as its pictures: no "no readable text" line.
        Assert.Contains("## Slide 2: Screenshot\n\n![Slide 2, picture 1](deck-assets/slide-02-1.jpg)\n", md);
        Assert.DoesNotContain("No readable text", md);
        Assert.Empty(deck.SlidesWithUnshownVisuals);
        Assert.Empty(deck.LeftOut);
    }

    [Fact]
    public void Pictures_on_one_slide_are_numbered_in_reading_order()
    {
        var deck = Deck.Read(new PptxBuilder()
            .Media("a.png", Png(400, 400, seed: 1)).Media("b.png", Png(400, 400, seed: 2))
            .Slide(Title("Two") + PictureOf(100, 3000, "b.png", "Lower") + PictureOf(100, 1000, "a.png", "Upper"))
            .Build(), On);
        var md = Markdown(deck);
        Assert.Contains("![Slide 1, picture 1: Upper](deck-assets/slide-01-1.png)\n\n![Slide 1, picture 2: Lower](deck-assets/slide-01-2.png)", md);
    }

    [Fact]
    public void Emf_is_not_taken_and_its_slide_is_flagged()
    {
        var deck = Deck.Read(new PptxBuilder()
            .Media("image1.emf", Emf())
            .Slide(Title("Vector") + PictureOf(100, 1000, "image1.emf", "Org chart"))
            .Build(), On);
        Assert.Empty(deck.Pictures);
        var md = Markdown(deck);
        Assert.Contains("[picture (EMF, not extracted): Org chart]\n", md);
        Assert.Contains("*No readable text on this slide (a picture or embedded object, or empty): see the original deck.*", md);
        Assert.Equal([1], deck.SlidesWithUnshownVisuals);
    }

    [Fact]
    public void The_same_image_twice_is_written_once_and_linked_from_each_slide()
    {
        var logo = Png(600, 300, seed: 9);
        var deck = Deck.Read(new PptxBuilder()
            .Media("image1.png", logo).Media("image7.png", [.. logo])   // a second part with the same bytes
            .Slide(Title("One") + PictureOf(100, 1000, "image1.png"))
            .Slide(Title("Two") + Text(100, 500, "Text first"))
            .Slide(Title("Three") + PictureOf(100, 1000, "image7.png") + PictureOf(100, 2000, "image1.png"))
            .Build(), On);
        Assert.Single(deck.Pictures);
        var md = Markdown(deck);
        Assert.Contains("## Slide 1: One\n\n![Slide 1, picture 1](deck-assets/slide-01-1.png)\n", md);
        Assert.Contains("## Slide 3: Three\n\n![Slide 3, picture 1](deck-assets/slide-01-1.png)\n\n![Slide 3, picture 2](deck-assets/slide-01-1.png)\n", md);
    }

    [Fact]
    public void A_tiny_icon_is_skipped_and_the_slide_isnt_flagged_for_it()
    {
        var deck = Deck.Read(new PptxBuilder()
            .Media("icon.png", Png(32, 32)).Media("banner.gif", Gif(900, 120))
            .Slide(Title("Icons") + Text(100, 500, "Point one") + PictureOf(100, 1000, "icon.png", "Tick") + PictureOf(100, 2000, "banner.gif"))
            .Build(), On);
        Assert.Equal(["slide-01-1.gif"], deck.Pictures.Select(p => p.Name));   // 900 x 120: small on one side only, so kept
        var md = Markdown(deck);
        Assert.Contains("[image: Tick]\n\n![Slide 1, picture 1](deck-assets/slide-01-1.gif)\n", md);
        Assert.Empty(deck.SlidesWithUnshownVisuals);
    }

    [Fact]
    public void Past_the_cap_the_largest_are_left_out_and_listed()
    {
        var deck = Deck.Read(new PptxBuilder()
            .Media("big.png", Png(2000, 1000, padding: 600_000, seed: 1))
            .Media("medium.png", Png(1000, 800, padding: 300_000, seed: 2))
            .Media("small.jpeg", Jpeg(640, 480, padding: 50_000))
            .Slide(Title("Photos") + PictureOf(100, 1000, "medium.png"))
            .Slide(Title("More") + PictureOf(100, 1000, "big.png", "Stage") + PictureOf(100, 2000, "small.jpeg"))
            .Build(), On with { MaxPictureBytes = 700_000 });

        Assert.Equal(["slide-01-1.png", "slide-02-2.jpg"], deck.Pictures.Select(p => p.Name));
        var left = Assert.Single(deck.LeftOut);
        Assert.Equal(("slide-02-1.png", 2, PictureOutcome.LeftOut), (left.FileName, left.Slide, left.Outcome));
        Assert.True(left.Bytes > 600_000);
        var md = Markdown(deck);
        Assert.Contains("[picture (586 KB) left out by the deck's size cap for pictures: Stage]\n\n![Slide 2, picture 2](deck-assets/slide-02-2.jpg)", md);
        Assert.Equal([2], deck.SlidesWithUnshownVisuals);
    }

    [Fact]
    public void Layout_and_master_pictures_are_never_taken()
    {
        var deck = Deck.Read(new PptxBuilder()
            .Media("logo.png", Png(800, 800)).LayoutLogo("logo.png")
            .Slide(Title("Plain") + Text(100, 1000, "Words only"))
            .Build(), On);
        Assert.Empty(deck.Pictures);
        Assert.DoesNotContain("picture", Markdown(deck));
    }

    [Fact]
    public void Off_by_default_nothing_is_read_and_every_picture_slide_is_flagged()
    {
        var deck = Deck.Read(new PptxBuilder()
            .Media("image1.png", Png(800, 600))
            .Slide(Title("Shot") + Text(100, 500, "Caption") + PictureOf(100, 1000, "image1.png", "Screen"))
            .Build());
        Assert.Empty(deck.Pictures);
        Assert.Null(deck.Slides[0].Blocks[1].Picture);
        Assert.Contains("Caption\n\n[image: Screen]\n", DeckMarkdown.Write(deck));
        Assert.Equal([1], deck.SlidesWithUnshownVisuals);
    }

    [Fact]
    public void A_picture_whose_part_is_missing_says_so()
    {
        var deck = Deck.Read(new PptxBuilder()
            .Slide(Title("Gone") + PictureOf(100, 1000, "nowhere.png"))
            .Build(), On);
        Assert.Contains("[picture (not readable from the deck, not extracted)]", Markdown(deck));
        Assert.Equal([1], deck.SlidesWithUnshownVisuals);
    }

    [Fact]
    public void A_folder_with_spaces_is_escaped_in_the_link()
    {
        var deck = Deck.Read(new PptxBuilder().Media("a.png", Png(400, 400)).Slide(Title("X") + PictureOf(0, 0, "a.png", "A [bracketed] alt")).Build(), On);
        Assert.Contains("![Slide 1, picture 1: A \\[bracketed\\] alt](my%20deck-assets/slide-01-1.png)", Markdown(deck, "my deck-assets"));
    }

    [Theory]
    [InlineData("PNG", 800, 600)]
    [InlineData("JPEG", 1024, 768)]
    [InlineData("GIF", 300, 20)]
    public void Sizes_come_from_the_header(string format, int width, int height)
    {
        var bytes = format switch { "PNG" => Png(width, height), "JPEG" => Jpeg(width, height), _ => Gif(width, height) };
        Assert.Equal(format, ImageHeader.Format(bytes, "x.bin"));
        Assert.Equal((width, height), ImageHeader.Size(format, bytes));
    }

    [Fact]
    public void Other_formats_are_named_from_their_bytes_or_extension()
    {
        Assert.Equal("EMF", ImageHeader.Format(Emf(), "ppt/media/image3.emf"));
        Assert.Equal("TIFF", ImageHeader.Format("II*\0rest"u8, "x.tif"));
        Assert.Equal("SVG", ImageHeader.Format("<svg xmlns=\"\"/>"u8, "ppt/media/image9.svg"));
        Assert.Equal("WDP", ImageHeader.Format([0x49, 0x49, 0xBC, 0x01], "ppt/media/hdphoto1.wdp"));
    }
}
