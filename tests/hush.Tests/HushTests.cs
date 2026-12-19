using Hush;

public class HushTests
{
    [Theory]
    [InlineData("*", "anything", true)]
    [InlineData("*a*", "WhatsApp.Root", true)]
    [InlineData("*a*", "OneDrive", false)]
    [InlineData("one", "ONE", true)]          // plain text = exact match, any case
    [InlineData("one", "OneDrive", false)]
    [InlineData("on?", "on2", true)]
    [InlineData("one*", "OneDrive.Sync.Service", true)]
    [InlineData("a.b", "aXb", false)]         // regex characters are literal
    [InlineData("(x)", "(x)", true)]
    public void Matches_supports_star_and_question_mark(string pattern, string text, bool expected)
        => Assert.Equal(expected, Store.Matches(pattern, text));

    [Theory]
    [InlineData("300ms", 300)]
    [InlineData("5s", 5000)]
    [InlineData("5", 5000)]
    [InlineData("1.5s", 1500)]
    [InlineData("1m", 60_000)]
    [InlineData("2h", 7_200_000)]
    [InlineData(" 2 S ", 2000)]
    public void ParseDuration_reads_units(string text, int ms)
        => Assert.Equal(TimeSpan.FromMilliseconds(ms), Store.ParseDuration(text));

    [Theory]
    [InlineData("")]
    [InlineData("fast")]
    [InlineData("-5s")]
    [InlineData("5d")]
    public void ParseDuration_rejects_garbage(string text) => Assert.Null(Store.ParseDuration(text));

    [Theory]
    [InlineData(300, "300ms")]
    [InlineData(5000, "5s")]
    [InlineData(1500, "1500ms")]
    [InlineData(60_000, "1m")]
    [InlineData(7_200_000, "2h")]
    [InlineData(0, "0s")]
    public void FormatDuration_picks_largest_whole_unit(int ms, string expected)
        => Assert.Equal(expected, Store.FormatDuration(ms));

    [Fact]
    public void Old_state_file_without_new_fields_gets_defaults()
    {
        var file = Path.Combine(Path.GetTempPath(), $"hush-test-{Guid.NewGuid()}.json");
        try
        {
            File.WriteAllText(file, """{ "off": false, "apps": [ { "id": "one", "name": "OneDrive" } ] }""");
            var s = Store.Load(file);
            Assert.Equal(5000, s.TimeoutMs);
            Assert.Equal("auto", Assert.Single(s.Apps).Stop);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("WhatsApp.Root", new string[0], "wha")]
    [InlineData("WhatsApp.Root", new[] { "wha" }, "wh2")]
    [InlineData("WhatsApp.Root", new[] { "wha", "wh2" }, "wh3")]
    [InlineData("Docker Desktop", new string[0], "doc")]
    [InlineData("7z", new string[0], "7z")]
    [InlineData("7z", new[] { "7z" }, "7z2")]
    [InlineData("...", new string[0], "app")]
    public void NewId_takes_first_three_alphanumerics_and_resolves_clashes(string name, string[] taken, string expected)
        => Assert.Equal(expected, Store.NewId(name, taken));

    [Fact]
    public void ApprovedBytes_round_trip_matches_task_manager_format()
    {
        Assert.False(Store.IsApprovedOn(Store.ApprovedBytes(on: false)));
        Assert.True(Store.IsApprovedOn(Store.ApprovedBytes(on: true)));
        Assert.True(Store.IsApprovedOn(null));                  // no value = on
        Assert.True(Store.IsApprovedOn([6, 0, 0, 0]));          // seen on HKLM entries
        Assert.False(Store.IsApprovedOn([7, 0, 0, 0]));
        Assert.Equal(12, Store.ApprovedBytes(on: false).Length);
    }

    [Fact]
    public void State_survives_save_and_load()
    {
        var file = Path.Combine(Path.GetTempPath(), $"hush-test-{Guid.NewGuid()}.json");
        try
        {
            var state = new State
            {
                Off = true,
                Apps = [new AppEntry
                {
                    Id = "one", Name = "OneDrive", Path = @"C:\x\OneDrive.exe", AutostartOn = true, ClosesGracefully = false,
                    Autostart = [new AutostartEntry { Kind = "approved", Hive = "HKCU", Key = "k", Name = "OneDrive", Previous = "020000" }],
                }],
            };
            Store.Save(state, file);
            var loaded = Store.Load(file);

            Assert.True(loaded.Off);
            var app = Assert.Single(loaded.Apps);
            Assert.Equal("one", app.Id);
            Assert.True(app.AutostartOn);
            Assert.False(app.ClosesGracefully);
            Assert.Equal("020000", Assert.Single(app.Autostart).Previous);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("approved", null, true)]                        // no StartupApproved value = on
    [InlineData("approved", "020000000000000000000000", true)]
    [InlineData("approved", "030000004E8BCC96379EDB01", false)]
    [InlineData("task", "2", true)]
    [InlineData("task", "4", true)]                             // on by policy
    [InlineData("task", "1", false)]
    [InlineData("task", null, false)]
    [InlineData("desktop", null, true)]                         // no Hidden line = on
    [InlineData("desktop", "Hidden=false", true)]
    [InlineData("desktop", "Hidden = true", false)]
    [InlineData("service", "auto", true)]
    [InlineData("service", "delayed", true)]
    [InlineData("service", "manual", false)]
    [InlineData("service", null, false)]
    public void IsOn_reads_saved_autostart_values(string kind, string? value, bool expected)
        => Assert.Equal(expected, Store.IsOn(kind, value));

    [Fact]
    public void OnValue_turns_every_kind_on()
    {
        foreach (var kind in new[] { "approved", "task", "service", "desktop" })
            Assert.True(Store.IsOn(kind, Store.OnValue(kind)));
    }

    [Theory]
    [InlineData(2, false, "auto")]
    [InlineData(2, true, "delayed")]
    [InlineData(3, false, "manual")]
    [InlineData(4, false, "disabled")]
    [InlineData(1, false, null)]                                // system driver: not a service hush handles
    public void StartType_maps_registry_values(int start, bool delayed, string? expected)
        => Assert.Equal(expected, Store.StartType(start, delayed));

    [Theory]
    [InlineData("config", "WavesSysSvc", "manual", "sc.exe config \"WavesSysSvc\" start= demand")]
    [InlineData("config", "WavesSysSvc", "delayed", "sc.exe config \"WavesSysSvc\" start= delayed-auto")]
    [InlineData("config", "My Svc", "auto", "sc.exe config \"My Svc\" start= auto")]
    [InlineData("stop", "com.docker.service", null, "sc.exe stop \"com.docker.service\"")]
    public void ScCommand_builds_sc_calls(string verb, string service, string? start, string expected)
        => Assert.Equal(expected, Store.ScCommand(verb, service, start));

    [Theory]
    [InlineData("x\" & calc & \"")]                            // would break out of the quotes in the admin cmd line
    [InlineData("x|y")]
    [InlineData("")]
    public void ScCommand_refuses_unsafe_names(string service)
        => Assert.Throws<ArgumentException>(() => Store.ScCommand("stop", service));
}
