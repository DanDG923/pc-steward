using PCSteward.Application;
using PCSteward.Storage;

namespace PCSteward.Desktop;

/// <summary>
/// ADR-037 review item 3: the settings-fix record, read and written only under the common data gate, like every other store the
/// window uses.
/// </summary>
internal sealed class GatedCeFixRecordStore(ICeFixRecordStore store) : ICeFixRecordStore
{
    public Task SaveCeFixRecordsAsync(IReadOnlyList<CeFixRecordDraft> records, CancellationToken cancellationToken) =>
        DataOperationLease.RunAsync(token => store.SaveCeFixRecordsAsync(records, token), cancellationToken);

    public Task<IReadOnlyList<CeFixRecord>> GetCeFixRecordsAsync(CancellationToken cancellationToken) =>
        DataOperationLease.RunReadAsync(store.GetCeFixRecordsAsync, cancellationToken);

    public Task UpdateCeFixVerdictsAsync(IReadOnlyList<CeFixVerdictUpdate> updates, CancellationToken cancellationToken) =>
        DataOperationLease.RunAsync(token => store.UpdateCeFixVerdictsAsync(updates, token), cancellationToken);
}
