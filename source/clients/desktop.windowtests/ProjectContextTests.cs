using System.Text;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ProjectContextTests
{
    [AvaloniaFact]
    public async Task ContextCommandShowsPickedTextAndClearsDraftOffline()
    {
        const string context = "# Project context\nKeep the café example.\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(context));
        var vm = new WorkspaceViewModel
        {
            Draft = "/context",
            PickProjectContext = () => Task.FromResult<Stream?>(stream)
        };

        await vm.Send();

        Assert.Equal(context, vm.ProjectContextText);
        Assert.Equal("", vm.Draft);
        Assert.Equal(0, vm.Transcript.Count);

        vm.CloseProjectContext();

        Assert.Null(vm.ProjectContextText);
    }

    [AvaloniaFact]
    public async Task ContextCommandPreservesDraftWhenPickerIsCanceled()
    {
        var pickerCalls = 0;
        var vm = new WorkspaceViewModel
        {
            Draft = "/context",
            PickProjectContext = () =>
            {
                pickerCalls++;
                return Task.FromResult<Stream?>(null);
            }
        };

        await vm.Send();

        Assert.Equal(1, pickerCalls);
        Assert.Null(vm.ProjectContextText);
        Assert.Equal("/context", vm.Draft);
        Assert.Equal(0, vm.Transcript.Count);
    }
}
