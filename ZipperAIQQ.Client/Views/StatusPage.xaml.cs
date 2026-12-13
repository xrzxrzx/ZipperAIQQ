using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ZipperAIQQ.Client.ViewModels;

namespace ZipperAIQQ.Client.Views;

/// <summary>状态页：连接 + 运行信息。</summary>
public sealed partial class StatusPage : Page
{
    public StatusPage()
    {
        // x:Bind 需要，必须在 InitializeComponent 之前赋值
        Vm = App.Services.GetRequiredService<StatusViewModel>();
        InitializeComponent();
    }

    public StatusViewModel Vm { get; }

    private void TokenBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        Vm.Token = ((PasswordBox)sender).Password;
    }

    /// <summary>
    /// QQ AppSecret 的密码框（B8）：<see cref="PasswordBox"/> 的 <c>Password</c> 不是依赖属性，
    /// 没法 <c>x:Bind</c> 双向，所以与上面的 Token 一样用事件回填 VM。
    /// </summary>
    private void QqBotSecret_PasswordChanged(object sender, RoutedEventArgs e)
    {
        Vm.QqBotSecret = ((PasswordBox)sender).Password;
    }

    /// <summary>
    /// 保存 QQ 官方平台的凭据：走 VM 的命令（那里有"留空 = 不改"与错误提示），
    /// 成功后**把密码框擦掉** —— 明文没有留在界面上的理由，VM 那边清的是自己的字段。
    /// </summary>
    private async void SaveQqBot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Vm.SaveQqBotConfigCommand.ExecuteAsync(null);

            if (string.IsNullOrEmpty(Vm.QqBotSecret))
            {
                QqBotSecretBox.Password = string.Empty;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"保存 QQ 凭据失败：{ex}");
        }
    }

    /// <summary>重启服务端（#36）：二次确认后发命令；真正重新拉起靠外部守护脚本。</summary>
    private async void Restart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "重启服务端？",
                Content = "当前对话会中断约 2 秒（由守护脚本拉起）。没有运行守护脚本时需要手动启动。",
                PrimaryButtonText = "重启",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            DialogTheme.Apply(dialog);

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await Vm.RestartServerCommand.ExecuteAsync(null);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"重启服务端失败：{ex}");
        }
    }
}
