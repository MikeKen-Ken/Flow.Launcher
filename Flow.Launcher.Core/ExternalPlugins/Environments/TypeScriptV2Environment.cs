using System.Collections.Generic;
using System.IO;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.Core.ExternalPlugins.Environments
{
    internal class TypeScriptV2Environment : AbstractPluginEnvironment
    {
        private static readonly string ClassName = nameof(TypeScriptV2Environment);

        internal override string Language => AllowedLanguage.TypeScriptV2;

        internal override string EnvName => DataLocation.NodeEnvironmentName;

        internal override string EnvPath => Path.Combine(DataLocation.PluginEnvironmentsPath, EnvName);

        internal override string InstallPath => EnvPath;

        internal override string ExecutablePath => Path.Combine(InstallPath, "node.exe");

        internal override string FileDialogFilter => "Node.js|node.exe";

        internal override string PluginsSettingsFilePath
        {
            get => PluginSettings.NodeExecutablePath;
            set => PluginSettings.NodeExecutablePath = value;
        }

        internal TypeScriptV2Environment(List<PluginMetadata> pluginMetadataList, PluginsSettings pluginSettings) : base(pluginMetadataList, pluginSettings) { }

        internal override void InstallEnvironment()
        {
            // Automatic download of EOL Node.js 16.18.0 via Droplex is disabled; users configure a modern Node.js installation explicitly.
            API.LogWarn(ClassName, "Automatic Node.js runtime download is disabled. Please configure a local Node.js executable path.");
        }

        internal override PluginPair CreatePluginPair(string filePath, PluginMetadata metadata)
        {
            return new PluginPair
            {
                Plugin = new NodePluginV2(filePath),
                Metadata = metadata
            };
        }
    }
}
