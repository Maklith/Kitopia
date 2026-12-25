namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IHotKeyEditor
{
    void EditByUuid(string uuid, object? owner);
    void EditByUuid(string uuid, object? owner, string? initialValidationMessage, bool enableOnSave = false) =>
        EditByUuid(uuid, owner);
}