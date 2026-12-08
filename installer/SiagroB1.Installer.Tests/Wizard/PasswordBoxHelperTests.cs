using System.Windows.Controls;
using SiagroB1.Installer;

namespace SiagroB1.Installer.Tests.Wizard;

public class PasswordBoxHelperTests
{
    /// <summary>
    /// O valor de origem vazio é o caso da primeira instalação (token/senha ainda sem valor):
    /// a ponte tem de escutar a digitação mesmo assim, senão a tela acusa campo vazio.
    /// </summary>
    [Fact]
    public void Typing_reaches_the_bound_value_when_the_source_starts_empty()
    {
        var typed = RunOnSta(() =>
        {
            var box = new PasswordBox();
            PasswordBoxHelper.SetBoundPassword(box, "");
            box.Password = "c4ad-token";
            return PasswordBoxHelper.GetBoundPassword(box);
        });

        Assert.Equal("c4ad-token", typed);
    }

    [Fact]
    public void Existing_value_is_shown_and_typing_replaces_it()
    {
        var (shown, typed) = RunOnSta(() =>
        {
            var box = new PasswordBox();
            PasswordBoxHelper.SetBoundPassword(box, "antigo");
            var before = box.Password;
            box.Password = "novo";
            return (before, PasswordBoxHelper.GetBoundPassword(box));
        });

        Assert.Equal("antigo", shown);
        Assert.Equal("novo", typed);
    }

    private static T RunOnSta<T>(Func<T> action)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = action(); } catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw error;
        return result;
    }
}
