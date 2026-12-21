using System.Windows;
using System.Windows.Threading;

namespace VictusHallGuard.UI;

public partial class EmergencyCountdownWindow : Window
{
    private readonly DispatcherTimer _timer;
    private readonly bool _isDryRun;
    private int _remainingSeconds;

    public bool UserCancelled { get; private set; }
    public bool ShouldExecuteHibernate { get; private set; }

    public EmergencyCountdownWindow(string title, string reason, int countdownSeconds, bool isDryRun = false)
    {
        InitializeComponent();
        _isDryRun = isDryRun;
        _remainingSeconds = Math.Max(5, countdownSeconds);

        TitleText.Text = title;
        ReasonText.Text = reason;
        CountdownText.Text = $"{_remainingSeconds} sn";
        DryRunNote.Visibility = isDryRun ? Visibility.Visible : Visibility.Collapsed;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += Timer_Tick;
        _timer.Start();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        _remainingSeconds--;
        CountdownText.Text = $"{Math.Max(0, _remainingSeconds)} sn";
        if (_remainingSeconds <= 0)
        {
            _timer.Stop();
            ShouldExecuteHibernate = !_isDryRun;
            Close();
        }
    }

    private void CancelSnooze_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        UserCancelled = true;
        ShouldExecuteHibernate = false;
        Close();
    }

    private void HibernateNow_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        UserCancelled = false;
        ShouldExecuteHibernate = !_isDryRun;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
