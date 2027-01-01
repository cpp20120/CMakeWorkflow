namespace ApplicationFramework.PrivateDependency;

public static class PrivateVersion
{
    public static string Value => typeof(PrivateVersion).Assembly.GetName().Version!.ToString();
}
