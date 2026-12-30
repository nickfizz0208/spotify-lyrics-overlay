using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class SyncedLyrics
{
    internal Func<int, int, List<Line>> FixtureCatalog;
}

internal static partial class OverlayUpdateTests
{
    private static int RunAcceptance(string mode)
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "pull_request") return 2;
        try
        {
            if (mode == "--accept-settings" || mode == "--accept-restart")
                RunWindowsForms(() => AcceptSettings(mode == "--accept-restart"));
            else if (mode == "--accept-comparison") RunWindowsForms(AcceptComparison);
            else if (mode == "--accept-default") MeasureSwitchMode(false);
            else if (mode == "--accept-smart") MeasureSwitchMode(true);
            else return 2;
            Console.WriteLine("ACCEPT " + mode + " assertions=" + assertions);
            return assertions > 0 ? 0 : 1;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task AcceptSettings(bool restart)
    {
        var source = new SyncedLyrics();
        source.StopReading(); // use the real registry path without observing runner media
        using (var overlay = new Overlay(IntPtr.Zero, new string[0], source))
        {
            var window = overlay.OpenSettings();
            window.ShowCategory(1);
            await Task.Delay(60);
            var rows = Descendants(window.Content).OfType<SettingsWindow.Row>().ToList();
            var smart = (SettingsWindow.ToggleSwitch)rows.Single(r => r.Title == "智慧多語顯示").Control;
            var quality = (SettingsWindow.ToggleSwitch)rows.Single(r => r.Title == "依品質選版").Control;
            Assert(smart.Visible && quality.Visible && smart.On == restart && quality.On == restart &&
                source.SmartLanguage == restart && source.QualitySelection == restart,
                restart ? "fresh process displays both persisted switches" : "v1.11.0 upgrade starts with smart options off");
            Assert(source.Romanize && source.Translation == SyncedLyrics.ExistingTranslation &&
                source.Provider == SyncedLyrics.NetEase && source.CleanMode == 2 && source.RowCount == 5,
                "load non-default v1.11.0 settings in the real overlay");
            if (!restart)
            {
                smart.Flip();
                Assert(source.SmartLanguage && !source.QualitySelection, "independent language switch on settings page");
                quality.Flip();
                Assert(source.SmartLanguage && source.QualitySelection, "actual quality switch updates the engine");
            }
            window.ShowCategory(3);
            var hover = (SettingsWindow.ToggleSwitch)Descendants(window.Content).OfType<SettingsWindow.Row>()
                .Single(r => r.Title == "滑鼠懸停時淡化").Control;
            Assert(hover.On == restart && overlay.DimOnHover == restart,
                restart ? "hover dimming persisted across restart" : "upgrade defaults hover dimming to off");
            if (!restart)
            {
                hover.Flip();
                Assert(hover.On && overlay.DimOnHover, "hover switch enables dimming");
            }
            window.Close();
        }
    }

    private static List<SyncedLyrics.Line> FixtureRows(int id)
    {
        return Enumerable.Range(0, 8).Select(i => new SyncedLyrics.Line {
            Text = i == 0 ? "hello 오늘 world" : "sample number " + i,
            Seconds = i * 10, RecordingLength = 100, Source = id, Chinese = "測試句" + i,
            Words = id != SyncedLyrics.NetEase ? null :
                new[] { new SyncedLyrics.Word { Start = i * 10, End = i * 10 + 2, Until = i == 0 ? 14 : 15 } }
        }).ToList();
    }

    private static async Task InspectComparison(bool single)
    {
        Form dialog = null;
        try
        {
            for (int retry = 0; retry < 150; retry++)
            {
                await Task.Delay(40);
                dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.Text.StartsWith("比較版本 · "));
                if (dialog == null) continue;
                var grid = dialog.Controls.OfType<DataGridView>().Single();
                if (!dialog.Controls.OfType<Label>().Any(l => l.Text.StartsWith("★"))) continue;
                Assert(grid.Rows.Count == (single ? 1 : 2), "comparison restricts candidates to selected sources");
                var rated = grid.Rows.Cast<DataGridViewRow>().Single(r => r.Cells[0].Value.ToString() == "網易雲音樂");
                grid.CurrentCell = rated.Cells[0];
                string detail = dialog.Controls.OfType<TextBox>().Single().Text;
                Assert(rated.Cells[6].Value.ToString() == (single ? "證據不足" : "1 個來源") &&
                    detail.Contains(single ? "證據不足" : "1 個來源比對"), "grid and preview agree on independent timing evidence");
                Assert(rated.Cells[5].Value.ToString() == (single ? "85" : "100 ★") &&
                    detail.Contains("原始逐字 15/15") && detail.Contains("翻譯 10/10"),
                    "visible quality score and breakdown " + rated.Cells[5].Value + " " + detail.Split('\n')[0]);
                if (!single)
                {
                    var plain = grid.Rows.Cast<DataGridViewRow>().Single(r => r != rated);
                    grid.CurrentCell = plain.Cells[0];
                    var preview = dialog.Controls.OfType<TextBox>().Single();
                    Assert(preview.Text.Contains("原始逐字 0/15"), "switch to plain recording updates breakdown immediately");
                    grid.CurrentCell = rated.Cells[0];
                    Assert(preview.Text.Contains("原始逐字 15/15"), "switch back to timed recording restores breakdown");
                }
                return;
            }
            throw new TimeoutException("Comparison grid did not finish.");
        }
        finally { if (dialog != null) dialog.Close(); }
    }

    private static async Task AcceptComparison()
    {
        var source = new SyncedLyrics((song, cancel) => FixtureRows(SyncedLyrics.NetEase), key => null)
        {
            SmartLanguage = true, QualitySelection = true, Romanize = true, Karaoke = false,
            Translation = SyncedLyrics.ExistingTranslation, Provider = SyncedLyrics.NetEase
        };
        var calls = new List<int>();
        source.FixtureCatalog = (id, skip) =>
        {
            calls.Add(id);
            return skip == 0 && (id == SyncedLyrics.Kugou || id == SyncedLyrics.NetEase) ? FixtureRows(id) : null;
        };
        using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
        {
            overlay.Show();
            await source.ApplyTrack(Sample("Fixture", 1, DateTimeOffset.UtcNow, 100));
            for (int i = 0; i < 100 && source.CurrentReading == null; i++) await Task.Delay(20);
            Assert(source.CurrentReading == "oneul" && source.CurrentTranslation == "測試句0" && overlay.HasVisibleLyrics,
                "render Korean with English omitted from reading and translation visible");
            var original = source.Lines;
            var window = overlay.OpenSettings();
            foreach (bool single in new[] { true, false })
            {
                source.Provider = single ? SyncedLyrics.NetEase : SyncedLyrics.Automatic;
                window.ShowCategory(1);
                var button = Descendants(window.Content).OfType<SettingsWindow.FlatButton>().Single(b => b.Text == "比較版本");
                calls.Clear();
                var check = InspectComparison(single);
                button.Press();
                await check;
                Assert(!single || calls.All(id => id == SyncedLyrics.NetEase), "manual comparison never calls another source");
                Assert(source.Lines == original, "preview never replaces the playing version");
            }
            window.Close();
            overlay.Close();
        }
        int downloads = 0;
        var local = new SyncedLyrics((song, token) => { downloads++; return null; },
            key => SyncedLyrics.Parse("[00:00]我們在這裡\n[00:05]next"))
            { SmartLanguage = true, QualitySelection = true, Provider = SyncedLyrics.QQMusic };
        await local.ApplyTrack(Sample("Import", 1, DateTimeOffset.UtcNow, 100));
        Assert(downloads == 0 && local.Lines[0].Source == 0, "local LRC wins over manual provider with both switches on");
    }
}
