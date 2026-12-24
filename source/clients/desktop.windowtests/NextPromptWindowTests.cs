using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The suggestion behaves like the terminal's ghost prompt: it takes over the
// placeholder of the empty composer, Tab accepts it into the draft (never
// sending), and typing keeps the slot until it is used or cleared.
public sealed class NextPromptWindowTests
{
    [AvaloniaFact]
    public async Task SuggestionFillsThePlaceholderAndTabAcceptsIt()
    {
        using var session = new SuggestFake { Suggestion = "try the tests" };
        var vm = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            var field = Assert.IsAssignableFrom<TextBox>(editor.Child);
            Assert.Equal("Message Cercano…", field.PlaceholderText);
            await vm.LoadAsync(session, "local", default);
            await vm.HistoryLoaded;
            Assert.Equal("mine", vm.Selected?.Id);
            vm.StartSuggestionFetch();
            Assert.Equal("try the tests", vm.Suggestion); // the scripted fetch completes inline

            field = Assert.IsAssignableFrom<TextBox>(editor.Child);
            Assert.Equal("try the tests", field.PlaceholderText);
            Assert.Equal("", vm.Draft);

            // Typing keeps the suggestion slot; Avalonia only hides the placeholder
            // while text is present, so the placeholder value itself stays set.
            field.Focus();
            field.Text = "hello";
            Assert.Equal("hello", vm.Draft);
            Assert.Equal("try the tests", vm.Suggestion);
            Assert.Equal("try the tests", field.PlaceholderText);

            // Tab with a non-empty draft never fills the draft.
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.Equal("hello", vm.Draft);
            Assert.Equal("try the tests", vm.Suggestion);

            // Clearing the draft reveals the suggestion again and Tab accepts it.
            field.Text = "";
            Assert.Equal("", vm.Draft);
            Assert.True(field.Focus()); // the unaccepted Tab moved focus to the next control
            Assert.Equal("try the tests", field.PlaceholderText);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.Equal("try the tests", vm.Draft);
            Assert.Equal("", vm.Suggestion);
            Assert.Equal("Message Cercano…", field.PlaceholderText);
            Assert.Equal(0, session.Sends); // accepting never sends
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task TabWithNoSuggestionLeavesTheDraftAlone()
    {
        using var session = new SuggestFake();
        var vm = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            var field = Assert.IsAssignableFrom<TextBox>(editor.Child);
            Assert.True(field.Focus());
            await vm.LoadAsync(session, "local", default);
            await vm.HistoryLoaded;
            Assert.Equal("", vm.Suggestion);
            vm.Draft = "some draft";
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.Equal("some draft", vm.Draft);
            Assert.Equal("Message Cercano…", field.PlaceholderText);
            Assert.Equal(0, session.Sends);
        }
        finally { window.Close(); }
    }

    // Own pinned chat ("mine"), a silent turn stream, and a scripted suggestion.
    private class SuggestFake : IAgentSession, ITurnSession, INextPromptSession
    {
        public string? PinnedConversation { get; init; } = "mine";
        public string Suggestion { get; init; } = "";
        public int Sends { get; private set; }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Own", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            CancellationToken token)
        {
            Sends++;
            await Task.Yield();
            yield return new Agent.StreamProcessResponse
            {
                FinalResponse = new Agent.ProcessRequestResponse { Output = "done" },
            };
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public Task<string> SuggestNextAsync(string chat, CancellationToken token) =>
            Task.FromResult(Suggestion);

        public void Dispose() { }
    }
}
