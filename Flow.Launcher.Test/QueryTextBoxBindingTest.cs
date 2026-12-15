using System.ComponentModel;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Data;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
[Apartment(ApartmentState.STA)]
public class QueryTextBoxBindingTest
{
    private sealed class FakeQuerySource : INotifyPropertyChanged
    {
        private string _queryText = string.Empty;

        public string QueryText
        {
            get => _queryText;
            set
            {
                if (_queryText == value)
                    return;

                _queryText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(QueryText)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    [Test]
    public void EnsureOneWayTextBinding_RestoresBindingClearedByDirectLocalValueAssignment()
    {
        var source = new FakeQuerySource { QueryText = "initial" };
        var textBox = new TextBox { DataContext = source };
        textBox.SetBinding(TextBox.TextProperty, new Binding(nameof(FakeQuerySource.QueryText)) { Mode = BindingMode.OneWay });

        Assert.That(textBox.Text, Is.EqualTo("initial"));
        Assert.That(textBox.GetBindingExpression(TextBox.TextProperty), Is.Not.Null);

        // Simulate UI Automation ValuePattern.SetValue writing a local value directly, which clears OneWay binding.
        textBox.Text = "from-uia";
        textBox.CaretIndex = textBox.Text.Length;
        source.QueryText = textBox.Text;

        Assert.That(textBox.GetBindingExpression(TextBox.TextProperty), Is.Null);

        MainWindow.EnsureOneWayTextBinding(textBox, nameof(FakeQuerySource.QueryText));

        Assert.That(textBox.GetBindingExpression(TextBox.TextProperty), Is.Not.Null);
        Assert.That(textBox.Text, Is.EqualTo("from-uia"));
        Assert.That(textBox.CaretIndex, Is.EqualTo("from-uia".Length));

        // Subsequent ViewModel QueryText changes must continue updating the TextBox.
        source.QueryText = "restored-follow-up";
        Assert.That(textBox.Text, Is.EqualTo("restored-follow-up"));
    }

    [Test]
    public void EnsureOneWayTextBinding_WhenSameTextLocalAssignmentClearsBinding_NextQueryChangeUpdatesTextBox()
    {
        var source = new FakeQuerySource { QueryText = string.Empty };
        var textBox = new TextBox { DataContext = source };
        textBox.SetBinding(TextBox.TextProperty, new Binding(nameof(FakeQuerySource.QueryText)) { Mode = BindingMode.OneWay });

        // UIA ValuePattern.SetValue("") on an already-empty box does not fire TextChanged,
        // yet still replaces the OneWay binding with a local value.
        textBox.Text = string.Empty;
        Assert.That(textBox.GetBindingExpression(TextBox.TextProperty), Is.Null);

        // Next programmatic query change triggers PropertyChanged(nameof(QueryText)) -> EnsureOneWayTextBinding.
        source.QueryText = "history-or-filter-query";
        MainWindow.EnsureOneWayTextBinding(textBox, nameof(FakeQuerySource.QueryText));

        Assert.That(textBox.GetBindingExpression(TextBox.TextProperty), Is.Not.Null);
        Assert.That(textBox.Text, Is.EqualTo("history-or-filter-query"));
    }
}
