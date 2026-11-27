namespace AmneziaGeo.Decl;

/// <summary>Operating-system identities for installed client variants.</summary>
public static class BuildIdentity
{
#if AMNEZIAGEO_TEST_BUILD
    public const bool IsTest = true;
    public const string Name = "AmneziaGeoTest";
    public const string Label = "AmneziaGeo Test";
    public const string LinuxPackage = "amneziageo-test";
    public const string LinuxInterface = "awg-test";
    public const string AndroidPackage = "org.amneziageo.android.test";
#else
    public const bool IsTest = false;
    public const string Name = "AmneziaGeo";
    public const string Label = "AmneziaGeo";
    public const string LinuxPackage = "amneziageo";
    public const string LinuxInterface = "awg0";
    public const string AndroidPackage = "org.amneziageo.android";
#endif

    public const string AgentPipe = Name + ".Agent";
    public const string WindowsAgentService = Name + "Agent";
    public const string WindowsAppProcess = Name + ".Windows.App";
    public const string WindowsUiProcess = Name + ".Windows.Ui";
    public const string WindowsTrayProcess = Name + ".Windows.Tray";
}
