using Ferry.Core;
using Ferry.Core.Transport;
using Ferry.Probe;

string? Option(string name) => Array.IndexOf(args, "--" + name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
bool Flag(string name) => args.Contains("--" + name);

switch (args.FirstOrDefault())
{
    case "demo":
        // A pretend phone on a pretend cable, for working on the Windows app.
        await using (var phone = new FakePhone(photos: 260, photoBytes: int.Parse(Option("photo-bytes") ?? "3000000")))
        using (var usb = new FakeUsbMux(phone.Port))
        {
            int pause = int.Parse(Option("pause-ms") ?? "4");
            phone.Pace = () => Task.Delay(pause);
            phone.Allow = async (_, _) => { await Task.Delay(int.Parse(Option("allow-ms") ?? "1500")); return true; };
            if (Option("ask-ms") is { } ask) phone.AskForPhotos = () => Task.Delay(int.Parse(ask));
            foreach (var (name, size) in new[] { ("Trip notes.pdf", 1_840_000), ("Invoices/2026-11.pdf", 220_000), ("Invoices/2026-12.pdf", 240_000), ("Voice memo.m4a", 5_300_000) })
                phone.Files[name] = new FakePhone.Item(Path.GetFileName(name), new byte[size], DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Console.WriteLine($"FERRY_USBMUX={usb.Endpoint}");
            await Task.Delay(Timeout.Infinite);
        }
        return 0;

    case "browse":
        foreach (var phone in await Bonjour.BrowseAsync(TimeSpan.FromSeconds(3), default))
            Console.WriteLine($"{phone.Name} at {phone.Address}:{phone.Port}");
        return 0;

    case "check":
        return await PhoneCheck.RunAsync(new PhoneCheck.Options(
            Cable: Flag("cable"), Host: Option("host"), State: Option("state"), ExpectPhoto: Option("expect-photo"),
            SavePhoto: Option("save-photo"), ExpectOutbox: Flag("expect-outbox"), Quick: Flag("quick"), Show: Flag("show"), Hold: int.Parse(Option("hold") ?? "0")));

    default:
        Console.WriteLine("""
            ferry-probe demo                     pretend to be an iPhone on a cable
            ferry-probe browse                   list phones running Ferry on this Wi-Fi
            ferry-probe check --cable            test real transfers with the plugged-in iPhone
            ferry-probe check --host <address>   the same over the network
            """);
        return 2;
}
