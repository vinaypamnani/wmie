using NUnit.Framework;
using System.Diagnostics;
using System.Management;
using System.Text;
using WmiExplorer.Models;
using WmiExplorer.Presentation.ViewModels.Helpers;

namespace WmiExplorer.Tests;

[TestFixture]
public class PowerShellScriptGeneratorTests
{
    private const string ServicePath = "Win32_Service.Name=\"Winmgmt\"";

    [TestCase("Win32_Process.Handle=\"4\"", "Handle=\"4\"")]
    [TestCase("X.A=\"one,two\",B=3", "A=\"one,two\" AND B=3")]
    [TestCase("X.A=\"say \\\"a,b\\\"\",B=3", "A=\"say \\\"a,b\\\"\" AND B=3")]
    [TestCase("X.A=\"C:\\\\\",B=3", "A=\"C:\\\\\" AND B=3")]
    [TestCase("X=@", "")]
    [TestCase("X=\"a.b\"", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void FilterFromPath_ConvertsKeys(string? path, string? expected)
    {
        Assert.That(PowerShellScriptGenerator.FilterFromPath(path), Is.EqualTo(expected));
    }

    [Test]
    public void FormatValue_ProducesPowerShellLiterals()
    {
        Assert.That(PowerShellScriptGenerator.FormatValue("it's"), Is.EqualTo("'it''s'"));
        Assert.That(PowerShellScriptGenerator.FormatValue("a\u2019b"), Is.EqualTo("'a\u2019\u2019b'"));
        Assert.That(PowerShellScriptGenerator.FormatValue(true), Is.EqualTo("$true"));
        Assert.That(PowerShellScriptGenerator.FormatValue(1.5), Is.EqualTo("1.5"));
        Assert.That(PowerShellScriptGenerator.FormatValue(new[] { "a", "b" }), Is.EqualTo("@('a', 'b')"));
    }

    [Test]
    public void InstanceMethod_WithoutInstance_NeverTargetsAllInstances([Values] bool legacy)
    {
        var script = Generator(legacy).ForMethod(Method("Win32_Process", "Terminate"), null, instancePath: null);

        Assert.That(script, Does.Contain("$Filter = '<KeyProperty"));
        Assert.That(script, Does.Contain("-Filter $Filter"));
    }

    [Test]
    public void CimScript_WithCredentials_UsesSession()
    {
        var script = Generator(legacy: false, useCredentials: true).ForClass("Win32_Process");

        Assert.That(script, Does.Contain("New-CimSession -ComputerName $ComputerName -Credential $Credential"));
        Assert.That(script, Does.Contain("Get-CimInstance -ClassName $ClassName -Namespace $Namespace -CimSession $Session"));
    }

    [Test]
    public void LegacyScript_WithCredentials_PassesCredential()
    {
        var script = Generator(legacy: true, useCredentials: true).ForInstance("Win32_Service", ServicePath);

        Assert.That(script, Does.Contain("-Filter $Filter -ComputerName $ComputerName -Credential $Credential"));
    }

    // The remaining tests run the generated script in Windows PowerShell, which has both modules.

    [Test]
    public void InstanceScript_ReturnsOnlyThatInstance([Values] bool legacy)
    {
        var script = Generator(legacy).ForInstance("Win32_Service", ServicePath);

        Assert.That(Run(script + "\"Count=$(@($Instance).Count) Name=$($Instance.Name)\""), Does.Contain("Count=1 Name=Winmgmt"));
    }

    [Test]
    public void InstanceMethodScript_RunsOnThatInstance([Values] bool legacy)
    {
        var script = Generator(legacy).ForMethod(Method("Win32_Service", "InterrogateService"), new Dictionary<string, object>(), ServicePath);

        // InterrogateService only asks the service to report its status. Without admin rights it returns a non-zero code.
        Assert.That(Run(script + "\"Target=$($Target.Name) Results=$(@($Result).Count) Code=$($Result.ReturnValue)\""),
            Does.Match(@"Target=Winmgmt Results=1 Code=\d+"));
    }

    [Test]
    public void StaticMethodScript_PassesParametersByName([Values] bool legacy)
    {
        // hDefKey is left out, so positional arguments would end up in the wrong place
        var values = new Dictionary<string, object>
        {
            ["sSubKeyName"] = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion",
            ["sValueName"] = "SystemRoot"
        };
        var script = Generator(legacy).ForMethod(Method("StdRegProv", "GetStringValue"), values, null);

        Assert.That(Run(script + "\"Value=$($Result.sValue)\""), Does.Contain(@"Value=C:\Windows").IgnoreCase);
    }

    private static PowerShellScriptGenerator Generator(bool legacy, bool useCredentials = false) => new()
    {
        ComputerName = useCredentials ? "SERVER" : null,
        IncludeComments = true,
        IncludeErrorHandling = true,
        Namespace = @"root\cimv2",
        UseCredentials = useCredentials,
        UseLegacyModule = legacy
    };

    private static WmiMethod Method(string className, string methodName)
    {
        var managementClass = new ManagementClass(@"root\cimv2", className, null);
        return new WmiMethod(managementClass.Methods[methodName], managementClass);
    }

    private static string Run(string script)
    {
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) },
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        // Don't let Windows PowerShell load PowerShell 7 modules when the tests are started from pwsh
        startInfo.Environment.Remove("PSModulePath");

        using var process = Process.Start(startInfo)!;
        return process.StandardOutput.ReadToEnd();
    }
}
