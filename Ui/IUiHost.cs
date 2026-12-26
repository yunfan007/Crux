using Crux.App;
using Crux.Models;

namespace Crux.Ui;

/// <summary>
/// UI 宿主能力：动作表与斜杠命令只通过此接口触发界面行为，
/// 避免业务代码反向依赖主循环实现。
/// </summary>
public interface IUiHost
{
    void Open(Overlay overlay);
    void CloseTop();
    void CloseAll();
    void Exit();
    void Repaint();
    void StartGeneration(string text);
    void Regenerate();
    void Interrupt();
    void NewSession(string name = null);
    void SwitchSession(Session session);
    void SetTheme(string key);
    void RefreshModels(bool force);
    void TestConnection();
    void ScrollToBottom();
    void ScrollToMessage(string messageId);
    void ApplySessionSettings();
    int ChatWidth { get; }
    void RunDetached(Func<TuiContext, Task> work, string busyText);

    /// <summary>把回调排到 UI 线程执行；后台任务修改状态必须走这里，不能直接写。</summary>
    void Post(Action action);
}
