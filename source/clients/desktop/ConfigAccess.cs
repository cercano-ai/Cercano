using Wire = global::Agent;

namespace Cercano.Desktop;

// The UpdateConfig fields that the connected host accepts, by UpdateConfigRequest field name.
// A limited host refuses most of them. The host still checks the owner and the values.
internal sealed class ConfigAccess
{
    // Every writable pinned host accepts these. A pinned host that does not report its
    // permissions may be a limited one, so nothing else is offered there.
    private static readonly string[] LegacyPinned = ["tool_loop_max_iterations", "elide_tool_results", "lossy_tool_elision"];
    private readonly HashSet<string>? fields; // null: every field

    private ConfigAccess(IEnumerable<string>? fields) => this.fields = fields?.ToHashSet(StringComparer.Ordinal);

    internal static ConfigAccess Read(Wire.GetConfigResponse config, bool pinned) => new(config.EditPermissions switch
    {
        { AllFields: true } => null,
        { } permissions => permissions.EditableFields,
        null => pinned ? LegacyPinned : null
    });

    internal bool Limited => fields != null;
    internal bool ReadOnly => fields is { Count: 0 };
    internal bool Allows(params string[] names) => fields == null || names.All(fields.Contains);
    internal bool Allows(Wire.UpdateConfigRequest patch) => Allows([.. Wire.UpdateConfigRequest.Descriptor.Fields.InDeclarationOrder()
        .Where(field => field.Accessor.GetValue(patch) is not "").Select(field => field.Name)]);
}
