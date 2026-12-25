using System.Diagnostics;
using Flow.Launcher.Core.Plugin;
using NUnit.Framework;

namespace Flow.Launcher.Test.Plugins;

[TestFixture]
public class PythonPluginSecurityTest
{
    [Test]
    public void BuildBootstrapScript_NeverInterpolatesPluginPaths()
    {
        var script = PythonPlugin.BuildBootstrapScript();

        Assert.Multiple(() =>
        {
            Assert.That(script, Does.Contain("os.environ['FLOW_PLUGIN_ENTRY']"));
            Assert.That(script, Does.Contain("FLOW_PLUGIN_ROOT"));
            Assert.That(script, Does.Not.Contain("r'"));
        });
    }

    [Test]
    public void ConfigurePythonEntryEnvironment_PreservesSpecialCharactersSafely()
    {
        var startInfo = new ProcessStartInfo();
        const string trickyDir = @"C:\Users\O'Brien\Plugins\demo'); import os; os.system('calc')#";
        const string trickyEntry = trickyDir + @"\main.py";

        PythonPlugin.ConfigurePythonEntryEnvironment(startInfo, trickyDir, trickyEntry);

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.EnvironmentVariables["FLOW_PLUGIN_ROOT"], Is.EqualTo(trickyDir));
            Assert.That(startInfo.EnvironmentVariables["FLOW_PLUGIN_ENTRY"], Is.EqualTo(trickyEntry));
            Assert.That(PythonPlugin.BuildBootstrapScript(), Does.Not.Contain("O'Brien"));
            Assert.That(PythonPlugin.BuildBootstrapScript(), Does.Not.Contain("calc"));
        });
    }
}
