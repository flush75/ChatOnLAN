using System.Text.Json;
using Microsoft.Win32;

namespace ChatOnLAN;

public sealed class Settings
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Nickname { get; set; } = Environment.UserName;
    public bool Sound { get; set; } = true;
    public bool Visual { get; set; } = true;
    public bool Startup { get; set; }
    public static Settings Load(string path)
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new(); }
        catch (IOException) { return new(); }
        catch (JsonException) { return new(); }
    }
    public void Save(string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }
    public void ApplyStartup()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (Startup) key.SetValue("ChatOnLAN", "\"" + Environment.ProcessPath + "\"");
        else key.DeleteValue("ChatOnLAN", false);
    }
}
