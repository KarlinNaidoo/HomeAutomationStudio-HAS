using HomeAutomation.Core.Events;
using HomeAutomation.Gateway.Services;

namespace HomeAutomation.Tests.Unit;

public class HomeConfigStoreTests
{
    [Fact]
    public async Task Corrupt_home_config_is_kept_aside_not_overwritten()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "home.json");
        await File.WriteAllTextAsync(path, "{\"rooms\": [ oops");
        using var bus = new InMemoryEventBus();
        var store = new HomeConfigStore(path, bus);
        Assert.Contains(store.Current.Rooms, r => r.Id == "kitchen");   // defaults
        var aside = Assert.Single(Directory.GetFiles(dir.FullName, "home.json.corrupt-*"));
        Assert.Equal("{\"rooms\": [ oops", await File.ReadAllTextAsync(aside));

        await store.UpdateAsync(c => c with { Settings = c.Settings with { HomeName = "New" } });
        Assert.Equal("{\"rooms\": [ oops", await File.ReadAllTextAsync(aside));
        Assert.Equal("New", new HomeConfigStore(path, bus).Current.Settings.HomeName);
        Assert.False(File.Exists(path + ".tmp"));
        dir.Delete(true);
    }
}
