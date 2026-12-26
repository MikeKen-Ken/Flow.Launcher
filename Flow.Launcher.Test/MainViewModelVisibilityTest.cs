using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.ViewModel;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
public class MainViewModelVisibilityTest
{
    [Test]
    public async Task HideAsync_FlipsVisibilityStatusImmediatelyAndIgnoresStaleCompletionAfterShowAsync()
    {
        var delayEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDelayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visibilityEvents = new List<bool>();

        var viewModel = CreateViewModel(new Settings());
        viewModel.BypassLoadingOrExitingCheck = true;
        viewModel.MainWindowVisibilityStatus = true;
        viewModel.MainWindowVisibility = Visibility.Visible;
        viewModel.HideDelayAsync = async _ =>
        {
            delayEntered.TrySetResult();
            await allowDelayFinish.Task;
        };
        viewModel.VisibilityChanged += (_, args) => visibilityEvents.Add(args.IsVisible);

        var hideTask = viewModel.HideAsync(reset: false);
        await delayEntered.Task;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.MainWindowVisibilityStatus, Is.False,
                "MainWindowVisibilityStatus must flip to false immediately once cloaked so ToggleFlowLauncher works in one press.");
            Assert.That(visibilityEvents, Is.EqualTo(new[] { false }));
        });

        // A single hotkey press while HideAsync is still awaiting its 50ms delay must call Show().
        viewModel.ToggleFlowLauncher();
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.MainWindowVisibilityStatus, Is.True);
            Assert.That(viewModel.MainWindowVisibility, Is.EqualTo(Visibility.Visible));
        });

        // Now let the superseded HideAsync complete; it must NOT collapse the newly shown window.
        allowDelayFinish.TrySetResult();
        await hideTask;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.MainWindowVisibilityStatus, Is.True,
                "Superseded HideAsync must not revert MainWindowVisibilityStatus after Show().");
            Assert.That(viewModel.MainWindowVisibility, Is.EqualTo(Visibility.Visible),
                "Superseded HideAsync must not collapse the window after Show().");
            Assert.That(visibilityEvents, Is.EqualTo(new[] { false, true }),
                "Superseded HideAsync must not emit a trailing VisibilityChanged(false) after Show().");
        });
    }

    private static MainViewModel CreateViewModel(Settings settings)
    {
        var viewModel = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        typeof(MainViewModel)
            .GetField("<Settings>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(viewModel, settings);
        return viewModel;
    }
}
