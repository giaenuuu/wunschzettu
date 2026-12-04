using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Testing;
using SkiaSharp;
using Wunschzettu.Api.Features.Wishes;
using Wunschzettu.Api.Features.Wishlists;

namespace Wunschzettu.Api.Tests;

public class ImageTests(AppFactory app) : IClassFixture<AppFactory>
{
    static byte[] Jpeg(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(SKColors.Orange);
        using var data = surface.Snapshot().Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    static Task<HttpResponseMessage> Upload(HttpClient c, Guid wishId, byte[] bytes, string name = "photo.jpg")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        content.Add(file, "file", name);
        return c.PostAsync($"/api/wishes/{wishId}/images", content);
    }

    [Fact]
    public async Task Uploads_become_resized_webp_files_served_with_long_caching()
    {
        var c = await app.UserAsync("img@example.com", "Img");
        var list = await c.Post("/api/wishlists", new { title = "Bilder" }).Read<WishlistDetailDto>();
        var wish = await c.Post($"/api/wishlists/{list.Id}/wishes", new { name = "Lampe" }).Read<WishDto>();

        var image = await Upload(c, wish.Id, Jpeg(3000, 2000)).Read<WishImageDto>();
        var res = await app.Anonymous().GetAsync(image.Url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("immutable", res.Headers.CacheControl!.ToString());
        using var decoded = SKBitmap.Decode(await res.Content.ReadAsByteArrayAsync());
        Assert.Equal((1600, 1067), (decoded.Width, decoded.Height));
        using var thumb = SKBitmap.Decode(await app.Anonymous().GetByteArrayAsync(image.ThumbUrl));
        Assert.Equal(480, thumb.Width);

        var shared = await app.Anonymous().GetAsync($"/api/shared/{list.ShareToken}").Read<SharedListDto>();
        Assert.Equal(image.Url, Assert.Single(shared.Wishes[0].Images).Url);

        for (var i = 0; i < 4; i++) await Upload(c, wish.Id, Jpeg(200, 200)).Ok();
        await Upload(c, wish.Id, Jpeg(200, 200)).Fails(409, "too-many-images");

        await c.DeleteAsync($"/api/wishes/{wish.Id}/images/{image.Id}").Ok();
        Assert.False(File.Exists(Path.Combine(app.ImagesDir, image.Url.Split('/').Last())));
    }

    [Fact]
    public async Task A_cropped_picture_replaces_the_old_one_in_place()
    {
        var c = await app.UserAsync("crop@example.com", "Crop");
        var list = await c.Post("/api/wishlists", new { title = "Bilder" }).Read<WishlistDetailDto>();
        var wish = await c.Post($"/api/wishlists/{list.Id}/wishes", new { name = "Lampe" }).Read<WishDto>();
        var first = await Upload(c, wish.Id, Jpeg(3000, 2000)).Read<WishImageDto>();
        for (var i = 0; i < 4; i++) await Upload(c, wish.Id, Jpeg(200, 200)).Ok(); // five pictures: uploading more is refused, replacing isn't

        MultipartFormDataContent Cut(byte[] bytes)
        {
            var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            content.Add(file, "file", "crop.jpg");
            return content;
        }

        var cropped = await c.PutAsync($"/api/wishes/{wish.Id}/images/{first.Id}", Cut(Jpeg(900, 900))).Read<WishImageDto>();
        Assert.Equal(first.Id, cropped.Id);
        Assert.NotEqual(first.Url, cropped.Url);
        Assert.False(File.Exists(Path.Combine(app.ImagesDir, first.Url.Split('/').Last())));
        using var decoded = SKBitmap.Decode(await app.Anonymous().GetByteArrayAsync(cropped.Url));
        Assert.Equal((900, 900), (decoded.Width, decoded.Height));

        var shared = await app.Anonymous().GetAsync($"/api/shared/{list.ShareToken}").Read<SharedListDto>();
        Assert.Equal(cropped.Url, shared.Wishes[0].Images[0].Url); // still the first picture

        await c.PutAsync($"/api/wishes/{wish.Id}/images/{Guid.NewGuid()}", Cut(Jpeg(10, 10))).Fails(404);
        await c.PutAsync($"/api/wishes/{wish.Id}/images/{first.Id}", Cut([1, 2, 3])).Fails(400, "not-an-image");
        var stranger = await app.UserAsync("crop-stranger@example.com", "S");
        await stranger.PutAsync($"/api/wishes/{wish.Id}/images/{first.Id}", Cut(Jpeg(10, 10))).Fails(404);
    }

    [Fact]
    public async Task Non_images_and_strangers_are_rejected()
    {
        var c = await app.UserAsync("img2@example.com", "Img");
        var list = await c.Post("/api/wishlists", new { title = "Bilder" }).Read<WishlistDetailDto>();
        var wish = await c.Post($"/api/wishlists/{list.Id}/wishes", new { name = "Lampe" }).Read<WishDto>();

        await Upload(c, wish.Id, "not an image"u8.ToArray()).Fails(400, "not-an-image");
        await Upload(await app.UserAsync("stranger@example.com"), wish.Id, Jpeg(10, 10)).Fails(404);
        await Upload(await app.GuestAsync("guest-img@example.com", "G"), wish.Id, Jpeg(10, 10)).Fails(403);
    }

    static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public async Task Phone_photos_are_stored_whatever_the_format()
    {
        var c = await app.UserAsync("phone@example.com", "Phone");
        var list = await c.Post("/api/wishlists", new { title = "Bilder" }).Read<WishlistDetailDto>();
        var wish = await c.Post($"/api/wishlists/{list.Id}/wishes", new { name = "Lampe" }).Read<WishDto>();

        async Task<SKBitmap> Stored(byte[] bytes, string name)
        {
            var image = await Upload(c, wish.Id, bytes, name).Read<WishImageDto>();
            return SKBitmap.Decode(await app.Anonymous().GetByteArrayAsync(image.Url));
        }
        static bool Blue(SKColor c) => c.Blue > c.Red;

        // iPhone 15 and newer: 24 MP, as HEIC (sent as it is by browsers that can't read HEIC) and as JPEG.
        using (var heic = await Stored(Fixture("iphone-24mp.heic"), "IMG_0001.HEIC"))
        {
            Assert.Equal((1600, 1200), (heic.Width, heic.Height));
            Assert.True(Blue(heic.GetPixel(10, 600)) && !Blue(heic.GetPixel(1590, 600)), "blue left, orange right");
        }
        using (var jpeg = await Stored(Jpeg(5712, 4284), "IMG_0002.JPG"))
            Assert.Equal((1600, 1200), (jpeg.Width, jpeg.Height));
        // A portrait photo: stored sideways with a rotation, which the stored picture has baked in.
        using (var portrait = await Stored(Fixture("portrait-rotated.heic"), "IMG_0003.HEIC"))
        {
            Assert.Equal((300, 400), (portrait.Width, portrait.Height));
            Assert.True(Blue(portrait.GetPixel(150, 10)) && !Blue(portrait.GetPixel(150, 390)), "blue on top, orange below");
        }
        using (var avif = await Stored(Fixture("shop.avif"), "bild.avif"))
            Assert.Equal((640, 480), (avif.Width, avif.Height));
    }

    [Fact]
    public async Task Refused_pictures_are_logged_with_the_reason()
    {
        var c = await app.UserAsync("img3@example.com", "Img");
        var list = await c.Post("/api/wishlists", new { title = "Bilder" }).Read<WishlistDetailDto>();
        var wish = await c.Post($"/api/wishlists/{list.Id}/wishes", new { name = "Lampe" }).Read<WishDto>();

        // 30 bytes that claim 10000x6000 pixels: refused before decoding.
        byte[] bomb = [.. "GIF89a"u8, 0x10, 0x27, 0x70, 0x17, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 0x44, 0x01, 0, 0x3B];
        await Upload(c, wish.Id, bomb, "bomb.gif").Fails(400, "not-an-image");
        await Upload(c, wish.Id, [0, 0, 0, 0x18, .. "ftypheic"u8, 0, 0, 0, 0], "broken.heic").Fails(400, "not-an-image");
        await Upload(c, wish.Id, "not an image, really"u8.ToArray(), "notes.txt").Fails(400, "not-an-image");

        var logged = app.Services.GetFakeLogCollector().GetSnapshot().Select(r => r.Message).ToList();
        Assert.Contains(logged, m => m.Contains("10000x6000: more than 50000000 pixels"));
        Assert.Contains(logged, m => m.Contains("Could not decode a Heic picture"));
        Assert.Contains(logged, m => m.Contains("20 bytes starting with \"not an image\""));
    }
}
