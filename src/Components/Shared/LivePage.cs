using BackupManager.Models;
using BackupManager.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace BackupManager.Components.Shared;

public abstract class LivePage : ComponentBase, IDisposable
{
    [Inject] protected BackupEngine Engine { get; set; } = default!;
    [Inject] protected IDbContextFactory<AppDbContext> DbFactory { get; set; } = default!;
    [Inject] protected BackupStorage Storage { get; set; } = default!;
    [Inject] protected IJSRuntime JS { get; set; } = default!;
    [CascadingParameter] protected Loc L { get; set; } = default!;

    protected string? NoticeText { get; set; }
    protected bool NoticeError { get; set; }

    protected abstract Task LoadAsync();

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        Engine.Changed += OnChanged;
        Engine.ProgressChanged += OnProgress;
    }

    private void OnChanged() => _ = InvokeAsync(async () =>
    {
        await LoadAsync();
        StateHasChanged();
    });

    private void OnProgress() => _ = InvokeAsync(StateHasChanged);

    protected void Ok(string text)
    {
        NoticeText = text;
        NoticeError = false;
    }

    protected void Fail(string text)
    {
        NoticeText = text;
        NoticeError = true;
    }

    protected ValueTask<bool> ConfirmAsync(string message) => JS.InvokeAsync<bool>("confirm", message);

    protected async Task StartBackupAsync(BackupService service)
    {
        var result = await Engine.StartAsync(service.Id, RunTrigger.Manual);
        var message = L.StartMessage(result, service.Name);
        if (result == StartResult.Started) Ok(message);
        else Fail(message);
    }

    protected async Task CancelBackupAsync(BackupService service)
    {
        if (await ConfirmAsync(L.T($"Cancel the running backup of \"{service.Name}\"?", $"بکاپ در حال اجرای «{service.Name}» لغو شود؟")))
            Engine.Cancel(service.Id);
    }

    public virtual void Dispose()
    {
        Engine.Changed -= OnChanged;
        Engine.ProgressChanged -= OnProgress;
        GC.SuppressFinalize(this);
    }
}
