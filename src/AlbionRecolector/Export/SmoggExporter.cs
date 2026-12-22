using AlbionRecolector.Albion;

namespace AlbionRecolector.Export;

/// <summary>Cada pocos segundos guarda en la carpeta Smogg-SA lo que cambió.</summary>
public sealed class SmoggExporter
{
    private readonly AlbionDispatcher _d;
    private readonly SmoggFolder _folder;
    private readonly Action<string> _log;
    private readonly Func<DateTime> _clock;
    private DateTime _estimatesWritten = DateTime.MinValue;

    /// <summary>Si solo cambiaron las fechas de los estimados, el archivo se reescribe como mucho cada este tiempo.</summary>
    public static readonly TimeSpan EstimateDatesEvery = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Si se da, las pestañas para las que devuelve true (la web ya las tiene) no se escriben en Vaults.json: en la carpeta
    /// temporal queda solo lo pendiente. Sin esto (con --carpeta o sin clave personal) se guardan todas, como antes.
    /// </summary>
    public Func<VaultTab, bool>? SkipSentTab { get; set; }

    public SmoggExporter(AlbionDispatcher dispatcher, SmoggFolder folder, Action<string> log, Func<DateTime>? clock = null)
    {
        _d = dispatcher;
        _folder = folder;
        _log = log;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Guarda lo que cambió. Devuelve los archivos escritos. Con <paramref name="closing"/> no deja nada para después.</summary>
    public IReadOnlyList<string> Flush(bool closing = false)
    {
        List<SmoggFolder.VaultDto>? vaults = null;
        List<SmoggFolder.EstimateDto>? estimates = null;
        SmoggFolder.PartyDto? party = null;
        string? siphoned = null;

        lock (_d.Sync)
        {
            _d.Vaults.ResolvePending(_clock());

            if (_d.Vaults.Changed)
            {
                var skip = SkipSentTab;
                var source = skip == null ? _d.Vaults.Vaults : _d.Vaults.Vaults.Select(v =>
                {
                    var copy = new Vault { ClusterIndex = v.ClusterIndex, Location = v.Location, MapType = v.MapType };
                    copy.Tabs.AddRange(v.Tabs.Where(t => t.LastUpdate != DateTime.MinValue && !skip(t)));
                    return copy;
                }).Where(v => v.Tabs.Count > 0).ToList();
                vaults = SmoggFolder.ToDto(source);
                _d.Vaults.Changed = false;
            }

            if (_d.Items.EstimatesChanged || (_d.Items.EstimateDatesChanged && (closing || _clock() - _estimatesWritten >= EstimateDatesEvery)))
            {
                estimates = SmoggFolder.ToDto(_d.Items.Estimates, _d.Items.SentEstimate);
                _d.Items.EstimatesChanged = _d.Items.EstimateDatesChanged = false;
                _estimatesWritten = _clock();
            }

            if (_d.Party.Changed)
            {
                var players = _d.Party.Snapshot();
                // sin party no se pisa la última capturada (sirve para cargarla en la CTA después de salir)
                if (players.Count > 0) party = SmoggFolder.ToDto(players, _d.Party.LastChangeUtc);
                _d.Party.Changed = false;
            }

            if (_d.Siphoned.Changed)
            {
                siphoned = SmoggFolder.ToText(_d.Siphoned.Snapshot());
                _d.Siphoned.Changed = false;
            }
        }

        var written = new List<string>();
        try
        {
            if (vaults != null) { _folder.Write(SmoggFolder.VaultsFile, vaults); written.Add(SmoggFolder.VaultsFile); }
            if (estimates != null) { _folder.Write(SmoggFolder.EstimatesFile, estimates); written.Add(SmoggFolder.EstimatesFile); }
            if (party != null) { _folder.Write(SmoggFolder.PartyFile, party); written.Add(SmoggFolder.PartyFile); }
            if (siphoned != null) { _folder.WriteText(SmoggFolder.SiphonedFile, siphoned); written.Add(SmoggFolder.SiphonedFile); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"No se pudo guardar en {_folder.Folder}: {e.Message}");
            lock (_d.Sync)
            {
                // se reintenta en la próxima vuelta
                if (vaults != null && !written.Contains(SmoggFolder.VaultsFile)) _d.Vaults.Changed = true;
                if (estimates != null && !written.Contains(SmoggFolder.EstimatesFile)) _d.Items.EstimatesChanged = true;
                if (party != null && !written.Contains(SmoggFolder.PartyFile)) _d.Party.Changed = true;
                if (siphoned != null && !written.Contains(SmoggFolder.SiphonedFile)) _d.Siphoned.Changed = true;
            }
        }
        return written;
    }
}
