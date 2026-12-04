using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopAICompanion.Modules;
using DesktopAICompanion.Plugins;

namespace DesktopAICompanion.Plugins
{
    // This transport records policy decisions and returns fixture data. It opens no connections.
    internal sealed class PaneCatalogFixture
    {
        internal readonly CompanionHost Host;
        internal readonly RemoteCatalog Catalog = new RemoteCatalog();
        internal readonly List<bool> Reads = new List<bool>();
        internal readonly List<string> Assets = new List<string>();
        internal Action<string> BeforeAsset;

        internal PaneCatalogFixture()
        {
            foreach (string id in new[] { "alpha", "bravo", "charlie" })
                Catalog.Packs.Add(new CatalogPack { Id = id, Name = id, Url = id });
            Catalog.Rejected.Add(new CatalogRejection { Id = "refused", Kind = CatalogRejection.Pack });
            Host = new CompanionHost((optIn, token) =>
            {
                token.ThrowIfCancellationRequested();
                Reads.Add(optIn);
                return Task.FromResult(Catalog);
            }, (url, digest, limit, optIn, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assets.Add(url + (optIn ? ":click" : ":ordinary"));
                BeforeAsset?.Invoke(url);
                return Task.FromResult(new byte[] { 7 });
            });
        }

        internal sealed class Batch : IDisposable
        {
            internal int Disposals;
            public void Dispose() { Disposals++; }
        }

        internal static bool CheckHost(StringBuilder sb)
        {
            var fixture = new PaneCatalogFixture();
            var host = fixture.Host;
            var action = new PaneAction();
            var pane = new OptionsPane();
            var other = new OptionsPane();
            var failed = new PaneAction();
            Func<Task<CatalogListing>, Task<string>> show = async read => (await read).Items.Count.ToString();
            bool ok = true;

            void Check(string word, bool pass)
            {
                sb.AppendLine((pass ? "PASS: " : "FAIL: ") + "catalog action: " + word);
                ok &= pass;
            }
            CompanionHost.CatalogClick Click(OptionsPane p, PaneAction a) =>
                host.CatalogClickFor(p, a, null, CancellationToken.None);
            host.BeginModuleInit("first");
            host.AddOptionsPane(pane);
            host.BindListing(action, CatalogKinds.Pack, show);
            host.EndModuleInit();
            host.BeginModuleInit("second");
            host.AddOptionsPane(other);
            host.EndModuleInit();
            Check("binding and pane registration perform no transport", fixture.Reads.Count == 0);
            bool BindRefused()
            {
                try { host.BindListing(new PaneAction(), CatalogKinds.Pack, show); }
                catch (InvalidOperationException) { return true; }
                return false;
            }
            Check("binding after Init is refused", BindRefused());
            host.BeginModuleInit("first");
            try
            {
                // A fresh thread stays distinct even when the suite itself runs on a pool thread.
                bool workerRefused = Task.Factory.StartNew(BindRefused, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
                Check("binding off the UI thread during Init is refused", workerRefused);
            }
            finally { host.EndModuleInit(); }
            Check("another owner's pane cannot dispatch the bound action", Click(other, action) == null);
            Check("an unattributed pane cannot dispatch a registered action", Click(new OptionsPane(), action) == null);
            host.BeginModuleInit("rolled-back");
            host.BindListing(failed, CatalogKinds.Pack, show);
            host.RollBackModuleInit();
            host.BeginModuleInit("first");
            bool reusable = true;
            try { host.BindListing(failed, CatalogKinds.Pack, show); }
            catch (ArgumentException) { reusable = false; }
            host.EndModuleInit();
            Check("an action from failed Init can be registered afresh", reusable);

            var once = Click(pane, action);
            string answer = once.RunAsync().GetAwaiter().GetResult();
            bool refused = false;
            try { once.RunAsync().GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { refused = true; }
            Check("one click is consumed before a synchronous catalog result, a replay starts no read",
                answer == "3" && refused && fixture.Reads.Count == 1 && fixture.Reads[0]);
            Click(pane, action).RunAsync().GetAwaiter().GetResult();
            Check("a second independent click can read", fixture.Reads.Count == 2);

            fixture.Reads.Clear();
            host.FetchCatalogItemsAsync(CatalogKinds.Pack).GetAwaiter().GetResult();
            host.FetchCatalogListingAsync(CatalogKinds.Pack).GetAwaiter().GetResult();
            host.DownloadCatalogItemAsync(CatalogKinds.Pack, "alpha").GetAwaiter().GetResult();
            Check("all ordinary catalog verbs withhold opt-in", fixture.Reads.Count == 3 &&
                fixture.Reads.TrueForAll(value => !value) && fixture.Assets[0] == "alpha:ordinary");

            var download = new PaneAction();
            Batch batch = null;
            bool throwInReceiver = false;
            var received = new List<string>();
            host.BeginModuleInit("first");
            host.BindSelectedDownloads<Batch>(download, CatalogKinds.Pack, ids => batch = new Batch(),
                (state, id, bytes, error) =>
                {
                    received.Add(id + (error == null && bytes != null ? ":bytes" : ":failed"));
                    if (throwInReceiver) throw new InvalidOperationException("fixture receiver");
                    return Task.CompletedTask;
                }, state => Task.FromResult("done"));
            host.EndModuleInit();
            string[] basket = { "missing", "bravo", "BRAVO" };
            CompanionHost.CatalogClick Start(CancellationToken token) =>
                host.CatalogClickFor(pane, download, () => basket, token);
            fixture.Reads.Clear();
            fixture.Assets.Clear();
            var frozen = Start(CancellationToken.None);
            basket[1] = "charlie";
            frozen.RunAsync().GetAwaiter().GetResult();
            Check("one frozen deduplicated basket reaches only catalogued assets", fixture.Reads.Count == 1 &&
                fixture.Reads[0] && string.Join(",", fixture.Assets) == "bravo:click" &&
                string.Join(",", received) == "missing:failed,bravo:bytes" && batch.Disposals == 1);
            fixture.Reads.Clear();
            fixture.Assets.Clear();
            basket = new string[0];
            Start(CancellationToken.None).RunAsync().GetAwaiter().GetResult();
            Check("an empty basket makes no catalog or asset request", fixture.Reads.Count == 0 && fixture.Assets.Count == 0);
            basket = new[] { "alpha", "bravo" };
            throwInReceiver = true;
            bool threw = false;
            try { Start(CancellationToken.None).RunAsync().GetAwaiter().GetResult(); }
            catch (InvalidOperationException ex) { threw = ex.Message == "fixture receiver"; }
            Check("receiver failure prevents the second asset and disposes once", threw &&
                string.Join(",", fixture.Assets) == "alpha:click" && batch.Disposals == 1);
            throwInReceiver = false;
            fixture.Assets.Clear();
            received.Clear();
            using (var lifetime = new CancellationTokenSource())
            {
                fixture.BeforeAsset = id => lifetime.Cancel();
                bool cancelled = false;
                try { Start(lifetime.Token).RunAsync().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { cancelled = true; }
                Check("retiring the view suppresses delivery and later requests", cancelled && received.Count == 0 &&
                    string.Join(",", fixture.Assets) == "alpha:click" && batch.Disposals == 1);
            }
            var retired = Click(pane, action);
            host.RetireCatalogOwner("first");
            bool stopped = false;
            try { retired.RunAsync().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { stopped = true; }
            Check("retiring the owner invalidates a captured click and its binding", stopped && Click(pane, action) == null);
            return ok;
        }
    }
}

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        internal static bool CatalogButtons(StringBuilder sb)
        {
            bool ok = true;
            var fixture = new PaneCatalogFixture();
            var host = fixture.Host;
            var check = new PaneAction { Label = "Check", InvokeAsync = async () =>
                (await host.FetchCatalogListingAsync(CatalogKinds.Pack)).Items.Count.ToString() };
            var download = new PaneAction { Label = "Download selected", InvokeAsync = () => Task.FromResult("ordinary") };
            var boundGroup = new PaneAction { Label = "Bound group only" };
            var boundList = new PaneAction { Label = "Bound list only" };
            var emptyGroup = new PaneAction { Label = "Empty group action" };
            var emptyList = new PaneAction { Label = "Empty list action" };
            var card = new ListCard { Title = "Packs", Filterable = true, Actions = new[] { check, download, boundList, emptyList },
                LoadItems = () => new[] { new ListItem { Id = "alpha", Checked = true }, new ListItem { Id = "bravo", Checked = true },
                    new ListItem { Id = "charlie" } }, SetChecked = (id, value) => { } };
            var pane = new OptionsPane { Title = "Fixture", Actions = new[] { boundGroup, emptyGroup }, Lists = new[] { card } };
            host.BeginModuleInit("fixture");
            host.AddOptionsPane(pane);
            host.BindListing(boundGroup, CatalogKinds.Pack, read => Task.FromResult(""));
            host.BindListing(boundList, CatalogKinds.Pack, read => Task.FromResult(""));
            host.BindListing(check, CatalogKinds.Pack, async read =>
            {
                CatalogListing listing = await read;
                await host.FetchCatalogItemsAsync(CatalogKinds.Pack);
                await Task.Run(() => host.FetchCatalogListingAsync(CatalogKinds.Pack));
                return listing.Items.Count + "/" + listing.Refused.Count;
            });
            host.BindSelectedDownloads<PaneCatalogFixture.Batch>(download, CatalogKinds.Pack, ids => new PaneCatalogFixture.Batch(),
                (batch, id, bytes, error) => Task.CompletedTask, batch => Task.FromResult("received"));
            host.EndModuleInit();
            using (var view = new Wpf.PaneView(pane, catalogHost: host))
            {
                var root = view.Build();
                var buttons = new List<Button>();
                var boxes = new List<CheckBox>();
                var filters = new List<TextBox>();
                CollectAll(root, buttons);
                CollectAll(root, boxes);
                CollectAll(root, filters);
                ok &= Check(sb, "catalog button: a bound group action renders without a fallback",
                    ButtonLabelled(buttons, boundGroup.Label) != null);
                ok &= Check(sb, "catalog button: a bound list action renders without a fallback",
                    ButtonLabelled(buttons, boundList.Label) != null);
                ok &= Check(sb, "catalog button: unbound actions without delegates stay hidden in groups and lists",
                    ButtonLabelled(buttons, emptyGroup.Label) == null && ButtonLabelled(buttons, emptyList.Label) == null);
                Button listing = ButtonLabelled(buttons, "Check"), selected = ButtonLabelled(buttons, "Download selected");
                if (listing == null || selected == null) return Check(sb, "catalog button: both real rendered controls exist", false);
                void Click(Button button) => button.Dispatcher.Invoke(() =>
                    button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
                listing.IsEnabled = false;
                Click(listing);
                ok &= Check(sb, "catalog button: a disabled control has no request", fixture.Reads.Count == 0);
                listing.IsEnabled = true;
                Click(listing);
                bool finished = PumpUntil(() => listing.IsEnabled, 5000);
                sb.AppendLine("  listing status=" + StatusOf(listing)?.Text + ", completed=" + finished +
                    ", transport choices=" + string.Join(",", fixture.Reads));
                ok &= Check(sb, "catalog button: cold listing includes refused entries and only that operation opts in",
                    finished && StatusOf(listing)?.Text == "3/1" && fixture.Reads.Count == 3 &&
                    fixture.Reads[0] && !fixture.Reads[1] && !fixture.Reads[2]);
                fixture.Reads.Clear();
                check.InvokeAsync().GetAwaiter().GetResult();
                ok &= Check(sb, "catalog button: invoking the module delegate directly is ordinary", fixture.Reads.Count == 1 && !fixture.Reads[0]);
                TextBox filter = filters.Find(t => (string)t.Tag == "Filter");
                CheckBox third = boxes.Find(b => (string)b.Tag == "charlie");
                if (filter == null || third == null) return Check(sb, "catalog button: real filter and third checkbox exist", false);
                filter.Text = "alpha";
                fixture.BeforeAsset = id => { if (id == "alpha") third.IsChecked = true; };
                Click(selected);
                ok &= Check(sb, "catalog button: checked hidden rows stay selected and later ticks wait for the next press",
                    StatusOf(selected)?.Text == "received" && string.Join(",", fixture.Assets) == "alpha:click,bravo:click");
                int before = fixture.Reads.Count;
                view.Dispose();
                Click(listing);
                ok &= Check(sb, "catalog button: a discarded control cannot start a request", fixture.Reads.Count == before);

                var unowned = new OptionsPane { Actions = new[] { check } };
                host.AddOptionsPane(unowned);
                using (var unownedView = new Wpf.PaneView(unowned, catalogHost: host))
                {
                    var controls = new List<Button>();
                    CollectAll(unownedView.Build(), controls);
                    var button = ButtonLabelled(controls, "Check");
                    int assetsBefore = fixture.Assets.Count;
                    if (button != null) Click(button);
                    ok &= Check(sb, "catalog button: a pane without an owner cannot dispatch or read",
                        button != null && host.ModuleOwningPane(unowned) == null &&
                        !CompanionHost.SameCatalogOwner(null, null) &&
                        fixture.Reads.Count == before && fixture.Assets.Count == assetsBefore);
                }
            }
            return ok;
        }
    }
}
