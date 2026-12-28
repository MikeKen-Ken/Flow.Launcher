using System.Runtime.CompilerServices;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedModels;

namespace Flow.Launcher.Core.Plugin.JsonRPCV2Models
{
    public class JsonRPCPublicAPI
    {
        private readonly IPublicAPI _api;

        public JsonRPCPublicAPI(IPublicAPI api)
        {
            _api = api;
        }

        public void ChangeQuery(string query, bool requery = false)
        {
            _api.ChangeQuery(query, requery);
        }

        public void CopyToClipboard(string text, bool directCopy = false, bool showDefaultNotification = true)
        {
            _api.CopyToClipboard(text, directCopy, showDefaultNotification);
        }

        public void SavePluginSettings()
        {
            _api.SavePluginSettings();
        }

        public void CheckForNewUpdate()
        {
            _api.CheckForNewUpdate();
        }

        public void ShowMsgError(string title, string subTitle = "")
        {
            _api.ShowMsgError(title, subTitle);
        }

        public void ShowMainWindow()
        {
            _api.ShowMainWindow();
        }

        public void HideMainWindow()
        {
            _api.HideMainWindow();
        }

        public bool IsMainWindowVisible()
        {
            return _api.IsMainWindowVisible();
        }

        public void ShowMsg(string title, string subTitle = "", string iconPath = "", bool useMainWindowAsOwner = true)
        {
            _api.ShowMsg(title, subTitle, iconPath, useMainWindowAsOwner);
        }

        public void OpenSettingDialog()
        {
            _api.OpenSettingDialog();
        }

        public string GetTranslation(string key)
        {
            return _api.GetTranslation(key);
        }

        public MatchResult FuzzySearch(string query, string stringToCompare)
        {
            return _api.FuzzySearch(query, stringToCompare);
        }

        public void LogDebug(string className, string message, [CallerMemberName] string methodName = "")
        {
            _api.LogDebug(className, message, methodName);
        }

        public void LogInfo(string className, string message, [CallerMemberName] string methodName = "")
        {
            _api.LogInfo(className, message, methodName);
        }

        public void LogWarn(string className, string message, [CallerMemberName] string methodName = "")
        {
            _api.LogWarn(className, message, methodName);
        }

        public void LogError(string className, string message, [CallerMemberName] string methodName = "")
        {
            _api.LogError(className, message, methodName);
        }

        public void BackToQueryResults()
        {
            _api.BackToQueryResults();
        }

        public void StartLoadingBar()
        {
            _api.StartLoadingBar();
        }

        public void StopLoadingBar()
        {
            _api.StopLoadingBar();
        }
    }
}
