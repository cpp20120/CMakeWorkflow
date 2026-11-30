using System.Globalization;

if (args.Length != 6 ||
    !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int duration) ||
    !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int payload) ||
    !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int artifacts) ||
    !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int artifactBytes) ||
    args[5] is not ("0" or "1"))
{
    return 2;
}

if (duration > 0)
{
    await Task.Delay(duration);
}

if (payload > 0)
{
    string data = new('x', payload);
    await Console.Out.WriteAsync(data);
    await Console.Error.WriteAsync(data);
}

if (artifacts > 0)
{
    _ = Directory.CreateDirectory(args[4]);
    byte[] data = new byte[artifactBytes];
    for (int i = 0; i < artifacts; i++)
    {
        await File.WriteAllBytesAsync(Path.Combine(args[4], i.ToString(CultureInfo.InvariantCulture)), data);
    }
}

return args[5] == "1" ? 1 : 0;
