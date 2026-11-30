using System.Text.Json;

namespace AIUsageDock;

internal sealed record CodexAccount(int Slot, string? Label = null, string Service = "codex", string? ProfileId = null)
{
    public string Id => ProfileId ?? (Service == "codex" && Slot == 1 ? "codex" : $"{Service}{Slot}");
    public string Name => string.IsNullOrWhiteSpace(Label) ? $"{(Service == "claude" ? "Claude" : "Codex")} {Slot}" : Label;
}

internal sealed class AccountCatalog
{
    private sealed record State(int NextSlot, CodexAccount[] Accounts);
    private readonly string _path;
    private readonly object _gate = new();
    private State _state;
    public UsageServiceClient? Service { get; }
    public event EventHandler? Changed;

    public AccountCatalog(string path, bool preserveLegacyProfiles = false, UsageServiceClient? service = null)
    {
        _path = path;
        Service = service;
        if (File.Exists(path))
        {
            // Do not overwrite corrupt metadata and orphan existing logins.
            _state = JsonSerializer.Deserialize<State>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Account list is empty or invalid");
            if (_state.NextSlot < 1 || _state.Accounts.Any(a => a.Slot < 1 || a.Slot >= _state.NextSlot || a.Service is not ("codex" or "claude"))
                || _state.Accounts.Select(a => a.Slot).Distinct().Count() != _state.Accounts.Length)
                throw new InvalidDataException("Invalid account identifiers");
        }
        else
        {
            _state = service is not null ? new State(1, []) : preserveLegacyProfiles
                ? new State(3, [new(1), new(2)]) : new State(2, [new(1)]);
            Persist(_state);
        }
    }

    public static string DefaultPath => Path.Combine(CodexProfiles.Root, "accounts.json");
    public CodexAccount[] Accounts { get { lock (_gate) return _state.Accounts.ToArray(); } }

    public CodexAccount Add(string service = "codex")
    {
        if (service is not ("codex" or "claude")) throw new ArgumentException("Unknown service");
        if (Service is not null)
        {
            var count = Accounts.Count(existing => existing.Service == service);
            var created = Service.CreateAsync(service, $"{(service == "codex" ? "Codex" : "Claude")} {count + 1}").GetAwaiter().GetResult();
            return InsertRemote(created);
        }
        CodexAccount account;
        lock (_gate)
        {
            account = new(_state.NextSlot, Service: service);
            var next = new State(checked(_state.NextSlot + 1), [.. _state.Accounts, account]);
            Persist(next);
            _state = next;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return account;
    }

    public void Remove(int slot)
    {
        if (Service is not null && Accounts.FirstOrDefault(a => a.Slot == slot) is { } profile)
            Service.RemoveAsync(profile.Id).GetAwaiter().GetResult();
        lock (_gate)
        {
            var next = _state with { Accounts = _state.Accounts.Where(a => a.Slot != slot).ToArray() };
            Persist(next);
            _state = next;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Rename(int slot, string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 60 || name.Any(char.IsControl))
            throw new ArgumentException("Enter a name of 1–60 characters");
        if (Service is not null && Accounts.FirstOrDefault(a => a.Slot == slot) is { } profile)
            Service.RenameAsync(profile.Id, name).GetAwaiter().GetResult();
        lock (_gate)
        {
            if (!_state.Accounts.Any(a => a.Slot == slot)) throw new InvalidOperationException("Band no longer exists");
            var next = _state with { Accounts = _state.Accounts.Select(a => a.Slot == slot ? a with { Label = name } : a).ToArray() };
            Persist(next);
            _state = next;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private CodexAccount InsertRemote(UsageServiceClient.Profile profile)
    {
        CodexAccount account;
        lock (_gate)
        {
            if (_state.Accounts.FirstOrDefault(a => a.Id == profile.Id) is { } existing) return existing;
            account = new(_state.NextSlot, profile.Name, profile.Provider, profile.Id);
            var next = new State(checked(_state.NextSlot + 1), [.. _state.Accounts, account]);
            Persist(next);
            _state = next;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return account;
    }

    public async Task SyncAsync()
    {
        if (Service is null) return;
        State previous;
        lock (_gate) previous = _state;
        var remote = await Service.GetProfilesAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (!ReferenceEquals(previous, _state)) return;
            int slot = _state.NextSlot;
            var profiles = remote.Select(profile =>
            {
                var existing = _state.Accounts.FirstOrDefault(a => a.Id == profile.Id);
                return existing is null ? new CodexAccount(slot++, profile.Name, profile.Provider, profile.Id)
                    : existing with { Label = profile.Name };
            }).OrderBy(a => a.Slot).ToArray();
            if (profiles.SequenceEqual(_state.Accounts)) return;
            var next = new State(slot, profiles);
            Persist(next);
            _state = next;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Persist(State state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, _path, overwrite: true);
    }
}
