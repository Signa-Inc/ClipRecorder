namespace Ghostclip.Page.Tests;

// Renaming, deleting and tagging the clip open in the player. Windows can't rename or delete a file that's open, so
// the player lets go of it first, and only when the app is really asked.
public class ClipFileTests(Edge edge)
{
    private const string Stem = "G_2026-11-16_10-00-00";
    private const string Path = @"C:\V\G\" + Stem + ".mp4";

    private static async Task<LibraryPage> OpenAsync(Edge edge)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(Stem), LibraryPage.Meta(1));
        await page.ClearPostedAsync();
        return page;
    }

    private static Task<bool> HoldsFileAsync(LibraryPage page) => page.EvalAsync<bool>("() => video.hasAttribute('src')");

    private static Task ClickAsync(LibraryPage page, string id) => page.EvalAsync($"() => $('{id}').click()");

    [Fact]
    public async Task Rename_offers_the_name_without_its_extension_and_sends_the_new_one_after_letting_go()
    {
        await using var page = await OpenAsync(edge);
        await ClickAsync(page, "a-rename");
        var name = page.Page.Locator("#rename-name");
        Assert.Equal(Stem, await name.InputValueAsync());
        Assert.Equal(".mp4", await page.Page.Locator("#rename-ext").TextContentAsync());
        // All of it selected: typing replaces it.
        Assert.Equal(Stem.Length, await page.EvalAsync<int>("() => $('rename-name').selectionEnd - $('rename-name').selectionStart"));

        await name.FillAsync("  Boss fight ");
        await name.PressAsync("Enter");
        var sent = (await page.PostedAsync("rename")).Single();
        Assert.Equal(Path, sent.GetProperty("path").GetString());
        Assert.Equal("Boss fight", sent.GetProperty("name").GetString());
        Assert.False(await HoldsFileAsync(page));
    }

    [Fact]
    public async Task Rename_to_the_same_name_or_to_nothing_asks_nothing_and_keeps_playing()
    {
        await using var page = await OpenAsync(edge);
        var name = page.Page.Locator("#rename-name");
        foreach (var typed in new[] { Stem, "   " })
        {
            await ClickAsync(page, "a-rename");
            await name.FillAsync(typed);
            await name.PressAsync("Enter");
            Assert.True(await page.Page.Locator("#rename").IsHiddenAsync());
        }
        await ClickAsync(page, "a-rename");
        await name.FillAsync("Boss fight");
        await name.PressAsync("Escape");
        Assert.True(await page.Page.Locator("#rename").IsHiddenAsync());

        Assert.Empty(await page.PostedAsync("rename"));
        Assert.True(await HoldsFileAsync(page));
    }

    [Fact]
    public async Task F2_on_a_card_opens_it_with_its_name_to_change()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(Stem) } });
        await page.EvalAsync("() => document.querySelector('.card').focus()");
        await page.Page.Keyboard.PressAsync("F2");

        Assert.Equal(Path, await page.EvalAsync<string>("() => state.current.path"));
        Assert.True(await page.Page.Locator("#rename-name").IsVisibleAsync());
        Assert.Equal("rename-name", await page.EvalAsync<string>("() => document.activeElement.id"));
    }

    [Fact]
    public async Task Delete_asks_first_and_No_keeps_the_clip_playing()
    {
        await using var page = await OpenAsync(edge);
        await ClickAsync(page, "a-delete");
        Assert.True(await page.Page.Locator("#ask-panel").IsVisibleAsync());
        Assert.Empty(await page.PostedAsync("delete"));

        await ClickAsync(page, "ask-no");
        Assert.True(await page.Page.Locator("#ask-panel").IsHiddenAsync());
        Assert.Empty(await page.PostedAsync("delete"));
        Assert.True(await HoldsFileAsync(page));

        await ClickAsync(page, "a-delete");
        await ClickAsync(page, "ask-yes");
        Assert.Equal([Path], (await page.PostedAsync("delete")).Select(m => m.GetProperty("path").GetString()));
        Assert.False(await HoldsFileAsync(page));
    }

    [Fact]
    public async Task The_trash_button_then_Enter_deletes()
    {
        await using var page = await OpenAsync(edge);
        await page.Page.Locator("#a-delete").ClickAsync();
        await page.Page.Keyboard.PressAsync("Enter");
        Assert.Equal([Path], (await page.PostedAsync("delete")).Select(m => m.GetProperty("path").GetString()));
        Assert.True(await page.Page.Locator("#ask-panel").IsHiddenAsync());
    }

    [Fact]
    public async Task The_Delete_key_asks_and_Esc_stays_in_the_player()
    {
        await using var page = await OpenAsync(edge);
        await page.Page.Keyboard.PressAsync("Delete");
        Assert.True(await page.Page.Locator("#ask-panel").IsVisibleAsync());
        await page.Page.Keyboard.PressAsync("Escape");
        Assert.True(await page.Page.Locator("#ask-panel").IsHiddenAsync());
        Assert.Empty(await page.PostedAsync("delete"));
        Assert.Equal(Path, await page.EvalAsync<string>("() => state.current.path"));
    }

    [Fact]
    public async Task Backspace_leaves_the_player_like_Esc()
    {
        await using var page = await OpenAsync(edge);
        await page.Page.Keyboard.PressAsync("Backspace");
        Assert.True(await page.Page.Locator("#clip").IsHiddenAsync());
    }

    [Fact]
    public async Task After_a_trim_the_original_is_asked_about()
    {
        await using var page = await OpenAsync(edge);
        // The page's clock is held, so a slow machine can't run out the wait below by itself.
        await page.EvalAsync("() => { let t = performance.now(); performance.now = () => t; window.tick = ms => t += ms; }");
        await page.SendAsync(new { type = "done", op = "trim", path = Path, output = Path + ".trim.mp4" });
        Assert.Equal("Delete the original video?", await page.Page.Locator("#ask-title").TextContentAsync());
        // An Enter meant for something else, as the window pops up, deletes nothing.
        await page.Page.Keyboard.PressAsync("Enter");
        Assert.Empty(await page.PostedAsync("delete"));
        await page.EvalAsync("() => tick(600)");
        await page.Page.Keyboard.PressAsync("Enter");
        Assert.Equal([Path], (await page.PostedAsync("delete")).Select(m => m.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task The_trim_says_roughly_what_it_will_weigh()
    {
        await using var page = await OpenAsync(edge);
        var text = await page.EvalAsync<string>("() => { state.start = 0; state.end = currentMeta().duration / 2; layoutRange(); return $('t-range').textContent; }");
        var half = await page.EvalAsync<string>("() => fmtSize(state.current.bytes / 2)");
        Assert.Contains($"≈ {half}", text);
    }

    [Fact]
    public async Task Letter_keys_work_on_a_Russian_layout()
    {
        await using var page = await OpenAsync(edge);
        Assert.Equal("f", await page.EvalAsync<string>("() => letterOf({ key: 'а', code: 'KeyF' })"));
        Assert.Equal("a", await page.EvalAsync<string>("() => letterOf({ key: 'a', code: 'KeyQ' })"));
        Assert.Equal("escape", await page.EvalAsync<string>("() => letterOf({ key: 'Escape', code: 'Escape' })"));
    }

    [Fact]
    public async Task Rename_and_delete_never_ask_at_once()
    {
        await using var page = await OpenAsync(edge);
        await ClickAsync(page, "a-rename");
        await ClickAsync(page, "a-delete");
        Assert.True(await page.Page.Locator("#rename").IsHiddenAsync());
        await page.Page.Keyboard.PressAsync("Escape");
        await ClickAsync(page, "a-rename");
        Assert.True(await page.Page.Locator("#ask-panel").IsHiddenAsync());
    }

    [Fact]
    public async Task Tags_are_sent_on_Enter_and_a_list_coming_meanwhile_leaves_what_is_typed()
    {
        await using var page = await OpenAsync(edge);
        var tags = page.Page.Locator("#tags");
        await tags.FillAsync("clutch, ranked");
        // The list comes again while the field is in use: what's typed is newer.
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(Stem) } });
        Assert.Equal("clutch, ranked", await tags.InputValueAsync());

        await tags.PressAsync("Enter");
        var sent = (await page.PostedAsync("tags")).Single();
        // The app trims each one.
        Assert.Equal(["clutch", "ranked"], sent.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!.Trim()));
        Assert.False(await page.EvalAsync<bool>("() => document.activeElement === $('tags')"));
    }
}
