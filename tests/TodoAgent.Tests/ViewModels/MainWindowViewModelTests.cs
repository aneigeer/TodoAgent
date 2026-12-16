using TodoAgent.Desktop.ViewModels;

namespace TodoAgent.Tests.ViewModels;

public sealed class MainWindowViewModelTests
{
    [Fact]
    public void MainWindowViewModel_ShouldExposeInitialTitleAndStatus()
    {
        var viewModel = new MainWindowViewModel();

        Assert.Equal("TodoAgent", viewModel.Title);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.StatusMessage));
    }
}
