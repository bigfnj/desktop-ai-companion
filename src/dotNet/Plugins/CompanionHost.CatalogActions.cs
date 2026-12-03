using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    internal sealed partial class CompanionHost
    {
        internal delegate Task<RemoteCatalog> CatalogRead(bool proxySignIn, CancellationToken token);
        private readonly CatalogRead _readCatalog = RemoteCatalogClient.FetchSharedAsync;
        private readonly Func<string, string, int, bool, CancellationToken, Task<byte[]>> _readAsset = RemoteCatalogClient.DownloadVerifiedAsync;
        private readonly Dictionary<PaneAction, CatalogBinding> _catalogActions = new Dictionary<PaneAction, CatalogBinding>();
        private bool _catalogClosed;

        internal CompanionHost(CatalogRead readCatalog,
            Func<string, string, int, bool, CancellationToken, Task<byte[]>> readAsset) : this(null)
        {
            _readCatalog = readCatalog;
            _readAsset = readAsset;
        }

        private sealed class CatalogBinding
        {
            public string Owner;
            public bool NeedsSelection;
            public readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
            public Func<IReadOnlyList<string>, CancellationToken, Task<string>> Run;
        }

        public void BindListing(PaneAction action, string kind, Func<Task<CatalogListing>, Task<string>> show)
        {
            if (show == null) throw new ArgumentNullException(nameof(show));
            BindCatalogAction(action, kind, false, (ids, token) =>
            {
                Task<CatalogListing> read = ReadCatalogListingAsync(kind, proxySignIn: true, token: token);
                // A module may return without awaiting the listing. Observe an eventual transport fault too.
                _ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return show(read);
            });
        }

        public void BindSelectedDownloads<TBatch>(PaneAction action, string kind,
            Func<IReadOnlyList<string>, TBatch> begin, Func<TBatch, string, byte[], Exception, Task> receive,
            Func<TBatch, Task<string>> finish) where TBatch : class, IDisposable
        {
            if (begin == null || receive == null || finish == null)
                throw new ArgumentException("A selected download requires begin, receive and finish callbacks.");
            BindCatalogAction(action, kind, true, async (ids, token) =>
            {
                using (TBatch batch = begin(ids))
                {
                    if (batch == null) throw new InvalidOperationException("The module returned no download batch.");
                    string result;
                    try
                    {
                        RemoteCatalog catalog = null;
                        Exception catalogFailure = null;
                        if (ids.Count > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            try { catalog = await _readCatalog(proxySignIn: true, token: token); }
                            catch (Exception ex) when (!token.IsCancellationRequested) { catalogFailure = ex; }
                        }
                        foreach (string id in ids)
                        {
                            token.ThrowIfCancellationRequested();
                            byte[] bytes = null;
                            Exception failure = catalogFailure;
                            if (failure == null)
                            {
                                try { bytes = await DownloadFromCatalogAsync(catalog, kind, id, proxySignIn: true, token: token); }
                                catch (Exception ex) when (!token.IsCancellationRequested) { failure = ex; }
                            }
                            token.ThrowIfCancellationRequested();
                            await receive(batch, id, bytes, failure);
                        }
                        token.ThrowIfCancellationRequested();
                    }
                    finally { result = await finish(batch); }
                    return result;
                }
            });
        }

        private void BindCatalogAction(PaneAction action, string kind, bool selection,
            Func<IReadOnlyList<string>, CancellationToken, Task<string>> run)
        {
            if (!CanBindCatalogAction(Thread.CurrentThread.ManagedThreadId == _uiThreadId,
                _initLedger != null && !string.IsNullOrEmpty(_initialisingModuleId), _catalogClosed))
                throw new InvalidOperationException("Catalog buttons must be bound during the module's Init.");
            if (action == null || action.InvokeWithPendingAsync != null || (!IsPackKind(kind) && !IsPetKind(kind)))
                throw new ArgumentException("A catalog button requires an action, a supported kind and no pending-values callback.");
            if (_catalogActions.ContainsKey(action)) throw new ArgumentException("This action already has a catalog binding.");
            var binding = new CatalogBinding { Owner = _initialisingModuleId, NeedsSelection = selection, Run = run };
            _catalogActions.Add(action, binding);
            Ledger(delegate { RetireBinding(action, binding); });
        }

        private static bool CanBindCatalogAction(bool onUiThread, bool duringInit, bool closed) =>
            onUiThread && duringInit && !closed;

        internal static bool SameCatalogOwner(string bindingOwner, string paneOwner) =>
            !string.IsNullOrEmpty(bindingOwner) && string.Equals(bindingOwner, paneOwner, StringComparison.Ordinal);

        internal bool IsBoundCatalogAction(PaneAction action) => _catalogActions.ContainsKey(action);

        // Called by the enabled button's WPF Click. No grant is placed on the module, thread or async context.
        internal CatalogClick CatalogClickFor(OptionsPane pane, PaneAction action, Func<IReadOnlyList<string>> checkedIds,
            CancellationToken viewLifetime)
        {
            CatalogBinding binding;
            if (viewLifetime.IsCancellationRequested || _catalogClosed ||
                action == null || action.InvokeWithPendingAsync != null || !_catalogActions.TryGetValue(action, out binding) ||
                !SameCatalogOwner(binding.Owner, ModuleOwningPane(pane)) || (binding.NeedsSelection && checkedIds == null))
                return null;
            IReadOnlyList<string> selection = null;
            if (binding.NeedsSelection)
            {
                var ids = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string id in checkedIds())
                {
                    if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
                    if (ids.Count >= RemoteCatalogClient.MaximumEntries) throw new InvalidDataException("Too many selected catalog entries.");
                    ids.Add(id);
                }
                selection = ids.AsReadOnly();
            }
            return new CatalogClick(token => binding.Run(selection, token), viewLifetime, binding.Lifetime.Token);
        }

        internal sealed class CatalogClick
        {
            private Func<CancellationToken, Task<string>> _run;
            private readonly CancellationToken _view;
            private readonly CancellationToken _host;

            internal CatalogClick(Func<CancellationToken, Task<string>> run, CancellationToken view, CancellationToken host)
            {
                _run = run;
                _view = view;
                _host = host;
            }

            internal async Task<string> RunAsync()
            {
                var run = Interlocked.Exchange(ref _run, null);
                if (run == null) throw new InvalidOperationException("This catalog click was already handled.");
                using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_view, _host))
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    try { return await run(lifetime.Token); }
                    finally { lifetime.Cancel(); }
                }
            }
        }

        private void RetireBinding(PaneAction action, CatalogBinding binding)
        {
            _catalogActions.Remove(action);
            binding.Lifetime.Cancel();
            binding.Lifetime.Dispose();
        }

        internal void RetireCatalogOwner(string owner)
        {
            foreach (var pair in new List<KeyValuePair<PaneAction, CatalogBinding>>(_catalogActions))
                if (pair.Value.Owner == owner) RetireBinding(pair.Key, pair.Value);
        }

        private void RetireCatalogActions()
        {
            _catalogClosed = true;
            foreach (var pair in new List<KeyValuePair<PaneAction, CatalogBinding>>(_catalogActions))
                RetireBinding(pair.Key, pair.Value);
        }
    }
}
