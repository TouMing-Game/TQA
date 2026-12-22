using System.Collections.Generic;
using UnityEngine.UIElements;

namespace TQA.Editor
{
    internal sealed class SignalPanel
    {
        // 预置的只读监视页。
        private readonly VisualElement _page;
        // 虚拟列表只绑定当前可见行。
        private readonly ListView _list;
        // 按名称稳定排列的信号。
        private readonly List<Signals.Entry> _rows = new();
        // 上次显示的信号版本。
        private int _version = -1;

        // 监视不依赖 HTTP 服务或控制权限。
        internal SignalPanel(VisualElement page)
        {
            _page = page;
            _list = page.Q<ListView>("signal-list");
            _list.itemsSource = _rows;
            _list.bindItem = Bind;
            page.schedule
                .Execute(Refresh)
                .Every(250);
        }

        // 切换到信号页时立即同步。
        internal void Show(bool visible)
        {
            _page.EnableInClassList("hidden", !visible);
            if (visible)
                Refresh();
        }

        // 仅在信号发生变化时刷新可见行。
        private void Refresh()
        {
            if (_page.ClassListContains("hidden"))
                return;
            if (_version == Signals.Version)
                return;
            _version = Signals.Version;
            _rows.Clear();
            _rows.AddRange(Signals.All);
            _rows.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
            _page.Q<Label>("signal-count").text = $"共 {_rows.Count} 项";
            _page.Q("signal-empty").EnableInClassList("hidden", _rows.Count != 0);
            _list.RefreshItems();
        }

        // 当前状态和消费帧分别展示，手动重置不会伪造消费记录。
        private void Bind(VisualElement row, int index)
        {
            Signals.Entry entry = _rows[index];
            row.Q<Label>("signal-name").text = entry.Name;
            row.Q<Label>("signal-type").text = entry.IsTrigger ? "Trigger" : "Bool";
            var value = row.Q<Label>("signal-value");
            value.text = entry.Value ? "true" : "false";
            if (entry.IsTrigger)
                value.text = entry.Value ? "待消费" : "未挂起";
            value.EnableInClassList("active", entry.Value);
            row.Q<Label>("signal-frame").text = entry.Frame?.ToString() ?? "—";
            row.Q<Label>("signal-consumed").text = entry.ConsumedFrame?.ToString() ?? "—";
        }
    }
}
