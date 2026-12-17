namespace Kitopia.Desktop.Features.CustomScenario.Services;

public interface ITaskEditorOpenService
{
    void Open();
    void Open(global::Kitopia.Desktop.Features.CustomScenario.CustomScenario name);
    bool IsEditing(CustomScenario scenario);
    void Preview(string draftId, Func<CustomScenario> snapshot, bool open);
    void Preview(string draftId, Func<CustomScenario> snapshot, bool open, bool arrange) =>
        Preview(draftId, snapshot, open);
    void ClosePreview(string draftId);
}
