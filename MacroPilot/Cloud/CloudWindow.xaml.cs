using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using MacroPilot.Models;
using MacroPilot.Services;

namespace MacroPilot.Cloud;

public partial class CloudWindow : Window
{
    private readonly CloudClient _client = new();
    private CancellationTokenSource? _operation;
    public MacroPlan? Downloaded { get; private set; }
    public CloudWindow(IReadOnlyList<MacroPlan> plans, MacroPlan? selected)
    {
        InitializeComponent();
        LocalPlans.ItemsSource = plans;
        LocalPlans.SelectedItem = selected ?? plans.FirstOrDefault();
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowTitleBar(this, ThemeManager.EffectiveDark);
        Closing += (_, e) => { if (_operation != null) { e.Cancel = true; _operation.Cancel(); } };
        Closed += (_, _) => _client.Dispose();
        Loaded += async (_, _) =>
        {
            RefreshAccount();
            if (_client.Session != null) await Run(async ct => { await _client.CheckSession(ct); await Refresh(ct); });
        };
    }
    private void RefreshAccount()
    {
        bool logged = _client.Session != null;
        AccountLabel.Text = logged ? _client.Session!.Username : "尚未登录";
        LoginForm.Visibility = logged ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = PasswordToggle.Visibility = logged ? Visibility.Visible : Visibility.Collapsed;
        if (!logged)
        {
            PasswordForm.Visibility = Visibility.Collapsed;
            RemotePlans.ItemsSource = null;
            EmptyLabel.Text = "登录后可查看你的云端方案";
            EmptyLabel.Visibility = Visibility.Visible;
        }
        PlanControls.IsEnabled = logged && _operation == null;
    }
    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (_operation != null) return;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _operation = cancel;
        AccountControls.IsEnabled = PlanControls.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        StatusLabel.Text = "正在连接云端…";
        try { await action(cancel.Token); }
        catch (OperationCanceledException) { StatusLabel.Text = "操作已取消或超时。本地方案未被覆盖；上传结果不确定时请刷新云端列表。"; }
        catch (Exception ex) { StatusLabel.Text = ex is System.Net.Http.HttpRequestException ? "无法连接云端。本地方案和执行不受影响。" : ex.Message; }
        finally
        {
            _operation = null;
            AccountControls.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            RefreshAccount();
        }
    }
    private async Task Refresh(CancellationToken ct)
    {
        var result = await _client.List(ct);
        RemotePlans.ItemsSource = result.Plans;
        EmptyLabel.Text = "还没有云端方案";
        EmptyLabel.Visibility = result.Plans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusLabel.Text = $"云端共 {result.Plans.Count} 个方案。";
    }
    private async void Login_Click(object sender, RoutedEventArgs e) => await Authenticate(false);
    private async void Register_Click(object sender, RoutedEventArgs e) => await Authenticate(true);
    private async Task Authenticate(bool register)
    {
        string username = UsernameBox.Text.Trim(), password = PasswordBox.Password;
        if (register && ThemedDialog.Show($"创建账户“{username}”？请妥善保管密码；首版不提供邮箱找回。", "注册账户",
            MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await Run(async ct =>
        {
            await _client.Login(username, password, register, ct);
            PasswordBox.Clear();
            await Refresh(ct);
        });
    }
    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        PasswordForm.Visibility = Visibility.Collapsed;
        OldPasswordBox.Clear(); NewPasswordBox.Clear();
        await Run(async ct =>
        {
            try { await _client.Logout(ct); StatusLabel.Text = "已退出账户，本地方案保留。"; }
            catch
            {
                StatusLabel.Text = _client.Session == null
                    ? "已清除本机登录。云端会话撤销未获确认；可在其他设备修改密码使其失效。"
                    : "本机登录记录未能清除，请检查本地目录权限后重试。";
            }
        });
    }
    private void PasswordToggle_Click(object sender, RoutedEventArgs e)
        => PasswordForm.Visibility = PasswordForm.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        string old = OldPasswordBox.Password, next = NewPasswordBox.Password;
        await Run(async ct =>
        {
            await _client.ChangePassword(old, next, ct);
            OldPasswordBox.Clear(); NewPasswordBox.Clear(); PasswordForm.Visibility = Visibility.Collapsed;
            StatusLabel.Text = "密码已更新，其他设备需重新登录。";
        });
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Run(Refresh);
    private async void UploadNew_Click(object sender, RoutedEventArgs e) => await Upload(null);
    private async void UploadReplace_Click(object sender, RoutedEventArgs e)
    {
        if (RemotePlans.SelectedItem is not CloudPlanInfo remote) { StatusLabel.Text = "请先选择云端方案。"; return; }
        if (ThemedDialog.Show($"将用所选本地方案更新云端“{remote.Name}”（v{remote.Revision}）。是否继续？", "更新云端方案",
            MessageBoxButton.OKCancel) == MessageBoxResult.OK) await Upload(remote);
    }
    private async Task Upload(CloudPlanInfo? remote)
    {
        if (LocalPlans.SelectedItem is not MacroPlan local) { StatusLabel.Text = "请先选择本地方案。"; return; }
        await Run(async ct =>
        {
            // UI owns the live model; clone here so invalid local data is also reported by Run.
            var snapshot = local.Clone();
            string payload = await Task.Run(() => CloudPackage.Create(snapshot), ct);
            ct.ThrowIfCancellationRequested();
            var result = await _client.Upload(remote?.Id ?? Guid.NewGuid().ToString("N"), remote?.Revision ?? 0, payload, ct);
            await Refresh(ct);
            RemotePlans.SelectedItem = ((IEnumerable<CloudPlanInfo>)RemotePlans.ItemsSource).FirstOrDefault(p => p.Id == result.Id);
            StatusLabel.Text = $"已上传“{result.Name}”，云端版本 v{result.Revision}。";
        });
    }
    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (RemotePlans.SelectedItem is not CloudPlanInfo remote) { StatusLabel.Text = "请先选择云端方案。"; return; }
        MacroPlan? downloaded = null;
        await Run(async ct =>
        {
            var result = await _client.Download(remote.Id, ct);
            if (result.Metadata.Id != remote.Id) throw new System.IO.InvalidDataException("云端返回的方案标识不一致。");
            var ready = await Task.Run(() => CloudPackage.Read(result.Payload, result.Metadata.Sha256), ct);
            ct.ThrowIfCancellationRequested();
            downloaded = ready;
        });
        if (downloaded != null) { Downloaded = downloaded; DialogResult = true; }
    }
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (RemotePlans.SelectedItem is not CloudPlanInfo remote) { StatusLabel.Text = "请先选择云端方案。"; return; }
        if (ThemedDialog.Show($"删除云端“{remote.Name}”？本地副本不会被删除。", "删除云端方案", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await Run(async ct => { await _client.Delete(remote, ct); await Refresh(ct); });
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
}
