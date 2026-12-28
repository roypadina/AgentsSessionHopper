using System.Windows.Threading;

namespace SessionHopper.App;

internal sealed class UiThread(Dispatcher dispatcher) : IUiThread
{
    public void Post(Action action) => dispatcher.BeginInvoke(action);
}
