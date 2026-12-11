// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace NekoDrop.FlClashLink;

internal static class Program
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "nekodrop-clash-egress";

    static async Task<int> Main(string[] args)
    {
        string name = @"Local\NekoDrop.FlClashLink." + WindowsIdentity.GetCurrent().User!.Value;
        if (args is ["--stop"]) return await Stop(name);
        if (args is ["--disable"])
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            run?.DeleteValue(RunName, throwOnMissingValue: false);
            return await Stop(name);
        }
        if (args is ["--enable"])
        {
            if (await Stop(name) != 0) return 1;
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            run.SetValue(RunName, $"\"{Environment.ProcessPath}\"", RegistryValueKind.String);
        }
        else if (args.Length != 0) return 2;

        using var single = new Mutex(false, name, out bool first);
        if (!first) return 0;
        using var quit = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".stop");
        using var lifetime = new CancellationTokenSource();
        var directory = LinkStore.DefaultDirectory;
        ControllerSettings? settings;
        try { settings = ControllerSettings.Load(directory); }
        catch (Exception ex)
        {
            new LinkStore(directory).Status("waiting", detail: ex.GetType().Name);
            return 1;
        }
        var quitting = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => lifetime.Cancel(), null,
            Timeout.Infinite, true);
        var store = new LinkStore(directory, settings?.LeaseFileName() ?? "lease.json");
        var vergeStore = new LinkStore(directory, "lease-verge.json", "status-verge.json");
        var standaloneStore = new LinkStore(directory, "lease-clash.json", "status-clash.json");
        using var main = new EgressLink(store, settings);
        using var verge = new EgressLink(vergeStore, discover: ProxyDiscovery.Verge);
        using var standalone = new EgressLink(standaloneStore, discover: ProxyDiscovery.Standalone);
        using var monitor = new StationMonitor();

        Task<bool[]> Apply(Guid? id, string? alias, CancellationToken token) => settings is null
            ? Task.WhenAll(Reconcile(main, store, id, alias, token),
                           Reconcile(verge, vergeStore, id, alias, token),
                           Reconcile(standalone, standaloneStore, id, alias, token))
            : Task.WhenAll(Reconcile(main, store, id, alias, token));

        var receive = monitor.ReadStates(lifetime.Token);
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var tap = monitor.Read();
                if (tap.Known)
                {
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    request.CancelAfter(TimeSpan.FromSeconds(4));
                    await Apply(tap.Id, tap.Alias, request.Token);
                }
                await monitor.Wait(lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            quitting.Unregister(null);
            try { await receive; }
            catch (OperationCanceledException) { }
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return (await Apply(null, null, deadline.Token)).All(ok => ok) ? 0 : 1;
    }

    static async Task<bool> Reconcile(EgressLink link, LinkStore store, Guid? id, string? alias, CancellationToken token)
    {
        try
        {
            await link.Reconcile(id, alias, token);
            return true;
        }
        catch (Exception error)
        {
            // Keep only the exception type. Controller bodies can contain user settings.
            store.Status("waiting", detail: error.GetType().Name);
            return false;
        }
    }

    static async Task<int> Stop(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(name + ".stop", out var signal)) return 0;
        using (signal) signal.Set();
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (!Mutex.TryOpenExisting(name, out var watcher)) return 0;
            watcher.Dispose();
            await Task.Delay(100);
        }
        return 1;
    }
}
