namespace Cercano.Desktop;

public sealed partial class AgentSession
{
    private readonly object questionGate = new();
    private readonly Dictionary<string, Agent.InputRequest> openQuestions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> openInputIds = new(StringComparer.Ordinal); // ID to kind
    private readonly Dictionary<string, Agent.InputRequest> openPermissions = new(StringComparer.Ordinal);
    private Transport? questionTransport;
    private TaskCompletionSource questionsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal (Agent.InputRequest[] Open, bool HasSnapshot, Task Changed, string[] RequestIds) InputQuestions()
    {
        lock (questionGate)
        {
            var hasSnapshot = questionTransport != null && ReferenceEquals(questionTransport, transport);
            return (hasSnapshot ? openQuestions.Values.ToArray() : [], hasSnapshot, questionsChanged.Task,
                hasSnapshot ? openInputIds.Keys.ToArray() : []);
        }
    }

    /// Kinds of every open request, including ones this client does not know. Empty while disconnected.
    internal string[] InputRequestKinds()
    {
        lock (questionGate)
            return questionTransport != null && ReferenceEquals(questionTransport, transport) ? openInputIds.Values.ToArray() : [];
    }

    /// Permission requests still waiting, including those of helpers. Empty while disconnected.
    internal Agent.InputRequest[] OpenPermissions()
    {
        lock (questionGate)
            return questionTransport != null && ReferenceEquals(questionTransport, transport) ? openPermissions.Values.ToArray() : [];
    }

    private void ObserveInputRequests(Transport source, Agent.InputRequestState state)
    {
        if (!string.Equals(state.ConversationId, pin?.Conversation, StringComparison.Ordinal)) return;
        lock (questionGate)
        {
            if (transport != source || closingToken.IsCancellationRequested) return;
            if (state.Snapshot)
            {
                openQuestions.Clear();
                openInputIds.Clear();
                openPermissions.Clear();
                questionTransport = source;
            }
            if (questionTransport != source) return; // Every attachment starts with a snapshot.
            foreach (var request in state.Opened)
            {
                if (request.Id.Length != 0) openInputIds[request.Id] = request.Kind;
                if (request.Kind == "permission" && request.Id.Length != 0) openPermissions[request.Id] = request;
                if (request.Kind == "prose" && request.Id.Length != 0 && !string.IsNullOrWhiteSpace(request.Question))
                    openQuestions[request.Id] = request;
            }
            if (state.ClosedId.Length != 0)
            {
                openQuestions.Remove(state.ClosedId);
                openInputIds.Remove(state.ClosedId);
                openPermissions.Remove(state.ClosedId);
            }
            SignalQuestionChange();
        }
    }

    private void EndInputQuestions(Transport source)
    {
        lock (questionGate)
        {
            if (questionTransport != source) return;
            questionTransport = null;
            openQuestions.Clear();
            openInputIds.Clear();
            openPermissions.Clear();
            SignalQuestionChange();
        }
    }

    private void SignalQuestionChange()
    {
        var previous = questionsChanged;
        questionsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.SetResult();
    }
}

public sealed partial class WorkspaceViewModel
{
    private void FollowInputQuestions()
    {
        if (agent is AgentSession session) _ = WatchQuestionsAsync(session);
        else RefreshInputAttention();
    }

    private async Task WatchQuestionsAsync(AgentSession session)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session.Closing);
        try
        {
            // Read the cache and the *next* change signal together. This covers a
            // snapshot received before adoption without a subscribe/read race.
            while (!read.IsCancellationRequested && (ReferenceEquals(agent, session) ||
                session.PinnedConversation is { } id && ReferenceEquals(retained.GetValueOrDefault(id), session)))
            {
                var state = session.InputQuestions();
                RefreshInputAttention();
                if (session.PinnedConversation is { } chat)
                    ApplyInputQuestions(chat, state.Open, state.HasSnapshot);
                await state.Changed.WaitAsync(read.Token);
            }
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        finally
        {
            RefreshInputAttention();
        }
    }

    private void RefreshInputQuestions()
    {
        RestorePause();
        if (agent is not AgentSession { PinnedConversation: { } chat } session || lifetime.IsCancellationRequested) return;
        var state = session.InputQuestions();
        ApplyInputQuestions(chat, state.Open, state.HasSnapshot);
    }

    private void ApplyInputQuestions(string chat, Agent.InputRequest[] open, bool hasSnapshot)
    {
        // Do not append to a partially hydrated history or any other chat. A
        // background turn still owns its own rows when the user changes tabs.
        var rows = selected?.Id == chat && reading == null ? Transcript : active.GetValueOrDefault(chat)?.Rows;
        if (rows == null) return;
        if (!Owns(chat) && !(retained.TryGetValue(chat, out var owner) && OwnsTurn(chat, owner))) { open = []; hasSnapshot = false; }
        ShowInputQuestions(rows, open, hasSnapshot);
        AttachQuestion(chat, rows);
    }

    private const string QuestionRowPrefix = "q:";
    private const string QuestionClosed = "\n\n*Question no longer pending.*";

    internal static void ShowInputQuestions(TranscriptRows rows, Agent.InputRequest[] open, bool hasSnapshot)
    {
        const string prefix = QuestionRowPrefix;
        const string unavailable = "\n\n*Question status unavailable.*";
        var stillOpen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var request in open)
        {
            var id = prefix + request.Id;
            stillOpen.Add(id);
            var text = request.Source.Length == 0 ? request.Question : $"{request.Question}\n\n— {request.Source}";
            if (rows.Find(id) is { } existing) Update(existing, text);
            else rows.Append(new TranscriptRow(id, TranscriptKind.Info, text));
        }
        // A resolved/withdrawn question stays in the transcript as context for
        // the user's ordinary reply, but no longer looks like a pending prompt.
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!row.Id.StartsWith(prefix, StringComparison.Ordinal) || stillOpen.Contains(row.Id) ||
                row.Text.EndsWith(QuestionClosed, StringComparison.Ordinal)) continue;
            var text = row.Text.EndsWith(unavailable, StringComparison.Ordinal) ? row.Text[..^unavailable.Length] : row.Text;
            Update(row, text + (hasSnapshot ? QuestionClosed : unavailable));
        }

        void Update(TranscriptRow row, string text)
        {
            if (row.Text == text) return;
            row.Replace(text);
            rows.Refresh(row);
        }
    }
}
