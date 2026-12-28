using NUnit.Framework;
using NUnit.Framework.Legacy;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Core.Plugin.JsonRPCV2Models;
using Flow.Launcher.Plugin;
using Moq;
using System.Threading.Tasks;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;
using System.Linq;

namespace Flow.Launcher.Test.Plugins
{
    [TestFixture]
    // ReSharper disable once InconsistentNaming
    internal class JsonRPCPluginTest : JsonRPCPlugin
    {
        protected override string Request(JsonRPCRequestModel rpcRequest, CancellationToken token = default)
        {
            throw new System.NotImplementedException();
        }

        protected override Task<Stream> RequestAsync(JsonRPCRequestModel request, CancellationToken token = default)
        {
            var byteInfo = Encoding.UTF8.GetBytes(request.Parameters[0] as string ?? string.Empty);

            var resultStream = new MemoryStream(byteInfo);
            return Task.FromResult((Stream)resultStream);
        }

        [TestCase("{\"result\":[],\"DebugMessage\":null}", Description = "Empty Result")]
        [TestCase("{\"result\":[{\"JsonRPCAction\":null,\"Title\":\"something\",\"SubTitle\":\"\",\"ActionKeywordAssigned\":null,\"IcoPath\":null}],\"DebugMessage\":null}", Description = "One Result with Pascal Case")]
        [TestCase("{\"result\":[{\"jsonRPCAction\":null,\"title\":\"something\",\"subTitle\":\"\",\"actionKeywordAssigned\":null,\"icoPath\":null}],\"debugMessage\":null}", Description = "One Result with camel Case")]
        [TestCase("{\"result\":[{\"JsonRPCAction\":null,\"Title\":\"iii\",\"SubTitle\":\"\",\"ActionKeywordAssigned\":null,\"IcoPath\":null},{\"JsonRPCAction\":null,\"Title\":\"iii\",\"SubTitle\":\"\",\"ActionKeywordAssigned\":null,\"IcoPath\":null}],\"DebugMessage\":null}", Description = "Two Result with Pascal Case")]
        [TestCase("{\"result\":[{\"jsonrpcAction\":null,\"TItLE\":\"iii\",\"Subtitle\":\"\",\"Actionkeywordassigned\":null,\"icoPath\":null},{\"jsonRPCAction\":null,\"tiTle\":\"iii\",\"subTitle\":\"\",\"ActionKeywordAssigned\":null,\"IcoPath\":null}],\"DebugMessage\":null}", Description = "Two Result with Weird Case")]
        public async Task GivenVariousJsonText_WhenVariousNamingCase_ThenExpectNotNullResults_Async(string resultText)
        {
            var results = await QueryAsync(new Query
            {
                Search = resultText
            }, default);

            ClassicAssert.IsNotNull(results);

            foreach (var result in results)
            {
                ClassicAssert.IsNotNull(result);
                ClassicAssert.IsNotNull(result.AsyncAction);
                ClassicAssert.IsNotNull(result.Title);
            }

        }

        public static List<JsonRPCQueryResponseModel> ResponseModelsSource = new()
        {
            new JsonRPCQueryResponseModel(0, new List<JsonRPCResult>()),
            new JsonRPCQueryResponseModel(0, new List<JsonRPCResult>
            {
                new()
                {
                    Title = "Test1", SubTitle = "Test2"
                }
            })
        };

        [Test]
        public async Task GivenMarkdownPreviewContentType_WhenDeserializeJsonRpcResult_ThenPreviewContentTypeIsMarkdown()
        {
            const string resultText =
                """
                {
                  "result": [
                    {
                      "title": "Answer",
                      "subTitle": "*args in Python",
                      "preview": {
                        "description": "**`*args`** collects extra positional arguments.",
                        "contentType": "markdown"
                      }
                    }
                  ],
                  "debugMessage": null
                }
                """;

            var results = await QueryAsync(new Query
            {
                Search = resultText
            }, default);

            var result = results.Single();

            ClassicAssert.AreEqual(PreviewContentType.Markdown, result.Preview.ContentType);
            ClassicAssert.AreEqual("**`*args`** collects extra positional arguments.", result.Preview.Description);
        }

        [Test]
        public async Task GivenNoPreviewContentType_WhenDeserializeJsonRpcResult_ThenPreviewContentTypeIsImageWithTextAsync()
        {
            const string resultText =
                """
                {
                  "result": [
                    {
                      "title": "Answer",
                      "subTitle": "Plain result",
                      "preview": {
                        "description": "Plain description."
                      }
                    }
                  ],
                  "debugMessage": null
                }
                """;

            var results = await QueryAsync(new Query
            {
                Search = resultText
            }, default);

            var result = results.Single();

            ClassicAssert.AreEqual(PreviewContentType.ImageWithText, result.Preview.ContentType);
        }

        [Test]
        public async Task GivenPreviewVisibilityNever_WhenDeserializeJsonRpcResult_ThenPreviewVisibilityIsNeverAsync()
        {
            const string resultText =
                """
                {
                  "result": [
                    {
                      "title": "Ask",
                      "subTitle": "Type a question",
                      "previewVisibility": "never"
                    }
                  ],
                  "debugMessage": null
                }
                """;

            var results = await QueryAsync(new Query
            {
                Search = resultText
            }, default);

            var result = results.Single();

            ClassicAssert.AreEqual(PreviewVisibility.Never, result.PreviewVisibility);
        }

        [Test]
        public async Task GivenPreviewVisibilityAlways_WhenDeserializeJsonRpcResult_ThenPreviewVisibilityIsAlwaysAsync()
        {
            const string resultText =
                """
                {
                  "result": [
                    {
                      "title": "Answer",
                      "subTitle": "Markdown answer",
                      "preview": { "contentType": "markdown" },
                      "previewVisibility": "always"
                    }
                  ],
                  "debugMessage": null
                }
                """;

            var results = await QueryAsync(new Query
            {
                Search = resultText
            }, default);

            var result = results.Single();

            ClassicAssert.AreEqual(PreviewVisibility.Always, result.PreviewVisibility);
        }

        [Test]
        public async Task GivenContextData_WhenDeserializeJsonRpcResult_ThenContextDataIsKeptAsync()
        {
            const string resultText =
                """
                {
                  "result": [
                    {
                      "title": "Game",
                      "subTitle": "Launch game",
                      "contextData": ["game-id", 42]
                    }
                  ],
                  "debugMessage": null
                }
                """;

            var results = await QueryAsync(new Query
            {
                Search = resultText
            }, default);

            var contextData = (JsonElement)results.Single().ContextData;

            ClassicAssert.AreEqual("game-id", contextData[0].GetString());
            ClassicAssert.AreEqual(42, contextData[1].GetInt32());
        }

        [Test]
        public void JsonRPCPublicAPI_ExposesOnlyAllowlistedMethodsAndBlocksPrivilegedMethods()
        {
            var publicMethods = typeof(JsonRPCPublicAPI)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            var disallowedOnV2 = publicMethods
                .Select(m => m.Name)
                .Where(name => !JsonRPCPluginBase.AllowedApiMethods.Contains(name))
                .Distinct()
                .ToList();

            var forbiddenNames = new[]
            {
                nameof(IPublicAPI.ShellRun),
                nameof(IPublicAPI.UninstallPluginAsync),
                nameof(IPublicAPI.InstallPlugin),
                nameof(IPublicAPI.UpdatePluginAsync),
                nameof(IPublicAPI.OpenUrl),
                nameof(IPublicAPI.OpenWebUrl),
                nameof(IPublicAPI.OpenAppUri),
                nameof(IPublicAPI.OpenDirectory),
                nameof(IPublicAPI.RestartApp),
                nameof(IPublicAPI.SaveAppAllSettings),
                nameof(IPublicAPI.ReloadAllPluginData),
                "ReloadAllPluginDataAsync",
                nameof(IPublicAPI.HttpDownloadAsync),
                nameof(IPublicAPI.HttpGetStringAsync),
                nameof(IPublicAPI.HttpGetStreamAsync),
                nameof(IPublicAPI.AddActionKeyword),
                nameof(IPublicAPI.RemoveActionKeyword),
                nameof(IPublicAPI.OpenPluginSettingsWindow),
                nameof(IPublicAPI.GetAllPlugins),
                nameof(IPublicAPI.SavePluginCaches)
            };

            Assert.Multiple(() =>
            {
                Assert.That(disallowedOnV2, Is.Empty, "JsonRPCPublicAPI must not expose methods outside AllowedApiMethods.");
                foreach (var forbidden in forbiddenNames)
                {
                    Assert.That(
                        typeof(JsonRPCPublicAPI).GetMethod(forbidden, BindingFlags.Public | BindingFlags.Instance),
                        Is.Null,
                        $"Forbidden method '{forbidden}' must not be exposed on JsonRPCPublicAPI.");
                }
                Assert.That(publicMethods.Count(m => m.Name == nameof(JsonRPCPublicAPI.ShowMsg)), Is.EqualTo(1));
            });
        }

        [Test]
        public void ExecuteFlowLauncherAPI_BlocksPrivilegedMethodAndAllowsSafeMethod()
        {
            var apiMock = new Mock<IPublicAPI>();
            Context = new PluginInitContext(new PluginMetadata { Name = "TestV1Plugin" }, apiMock.Object);

            ExecuteFlowLauncherAPI(nameof(IPublicAPI.ShellRun), new object[] { "calc.exe", "cmd.exe" });
            ExecuteFlowLauncherAPI(nameof(IPublicAPI.ChangeQuery), new object[] { "hello", true });

            apiMock.Verify(a => a.ShellRun(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            apiMock.Verify(a => a.LogWarn(nameof(JsonRPCPluginBase), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            apiMock.Verify(a => a.ChangeQuery("hello", true), Times.Once);
        }
    }
}
