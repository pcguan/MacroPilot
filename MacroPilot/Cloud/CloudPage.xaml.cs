using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using MacroPilot.Models;
using MacroPilot.Services;

namespace MacroPilot.Cloud;

public partial class CloudPage : UserControl, IDisposable
{
    private readonly CloudAccountStore _account;
    private readonly CloudClient _client;
    private readonly HashSet<string> _downloadedVersions = new();
    private CancellationTokenSource? _operation;
    private bool _filling = true;
    private string _enteredPassword = "";
    private readonly List<MacroPlan> _downloaded = new();
    private readonly Action<List<MacroPlan>> _import;
    private TaskCompletionSource? _idle;
    public bool IsBusy => _operation != null;
    public Task CancelAndDrainAsync()
    {
        _operation?.Cancel();
        return _idle?.Task ?? Task.CompletedTask;
    }
    public void Dispose() => _client.Dispose();
    public CloudPage(IReadOnlyList<MacroPlan> plans, MacroPlan? selected, Action<List<MacroPlan>> import, string? profileDirectory = null)
    {
        _import = import;
        _account = new CloudAccountStore(profileDirectory);
        _client = new CloudClient(_account);
        InitializeComponent();
        LocalPlans.ItemsSource = plans;
        LocalPlans.SelectedItem = selected ?? plans.FirstOrDefault();
        FillLogin();
        _filling = false;
        Loaded += InitializeAccount;
    }
    private async void InitializeAccount(object sender, RoutedEventArgs args)
    {
        Loaded -= InitializeAccount;
        RefreshAccount();
        if (_account.Warning != null) StatusLabel.Text = _account.Warning;
        if (_account.State.AutoLogin) await Run(async ct =>
        {
            if (await CloudSignIn.Restore(_client, _account, ct)) await Refresh(ct);
            else StatusLabel.Text = "登录已过期，请输入密码登录；可勾选保存密码以便下次自动登录。";
        });
    }
    private void FillLogin()
    {
        _filling = true;
        UsernameBox.Text = _account.State.Username;
        PasswordBox.Password = _account.State.RememberPassword ? _account.State.Password : "";
        RememberPasswordBox.IsChecked = _account.State.RememberPassword;
        AutoLoginBox.IsChecked = _account.State.AutoLogin;
        _filling = false;
    }
    private void UsernameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_filling && !string.Equals(UsernameBox.Text.Trim(), _account.State.Username, StringComparison.OrdinalIgnoreCase))
            PasswordBox.Clear();
    }
    private void LoginOptions_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _account.SetPreferences(RememberPasswordBox.IsChecked == true, AutoLoginBox.IsChecked == true);
            if (_client.Session != null) _account.SaveSession(_client.Session);
            if (_client.Session != null && _account.State.RememberPassword)
            {
                if (_enteredPassword.Length > 0) _account.SavePassword(_enteredPassword);
                else if (_account.State.Password.Length == 0)
                    StatusLabel.Text = "已启用保存密码，下次输入密码登录时保存；当前会话仍可自动登录。";
            }
        }
        catch (Exception ex)
        {
            RememberPasswordBox.IsChecked = _account.State.RememberPassword;
            AutoLoginBox.IsChecked = _account.State.AutoLogin;
            StatusLabel.Text = "登录选项未能保存：" + ex.Message;
        }
    }
    private void RefreshAccount()
    {
        bool logged = _client.Session != null;
        AccountLabel.Text = logged ? _client.Session!.Username : "尚未登录";
        LoginForm.Visibility = logged ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = PasswordToggle.Visibility = logged ? Visibility.Visible : Visibility.Collapsed;
        AutoLoginBox.IsChecked = _account.State.AutoLogin;
        RememberPasswordBox.IsChecked = _account.State.RememberPassword;
        if (!logged)
        {
            PasswordForm.Visibility = Visibility.Collapsed;
            RemotePlans.ItemsSource = null;
            EmptyLabel.Text = "登录后可查看你的云端方案";
            EmptyLabel.Visibility = Visibility.Visible;
        }
        PlanControls.IsEnabled = logged && _operation == null;
        UpdateCounts();
    }
    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateCounts();
    private void UpdateCounts()
    {
        if (LocalCount == null || RemoteCount == null || LocalPlans == null || RemotePlans == null) return;
        UploadSelectedButton.IsEnabled = LocalPlans.SelectedItems.Count > 0;
        DownloadSelectedButton.IsEnabled = RemotePlans.SelectedItems.Count > 0;
        LocalCount.Text = $"{LocalPlans.SelectedItems.Count}/{LocalPlans.Items.Count} 已选";
        RemoteCount.Text = $"{RemotePlans.SelectedItems.Count}/{RemotePlans.Items.Count} 已选";
    }
    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (_operation != null) return;
        // Each HTTP request has its own deadline. A full batch may legitimately exceed two minutes.
        using var cancel = new CancellationTokenSource();
        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operation = cancel;
        AccountControls.IsEnabled = PlanControls.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        StatusLabel.Text = "正在连接云端…"; StatusLabel.ToolTip = null;
        try { await action(cancel.Token); }
        catch (OperationCanceledException) { StatusLabel.Text = "操作已取消或超时。已下载的副本保留；上传结果不确定时请刷新云端列表。"; }
        catch (Exception ex) { StatusLabel.Text = ex is System.Net.Http.HttpRequestException ? "无法连接云端。本地方案和执行不受影响。" : ex.Message; }
        finally
        {
            try
            {
                if (_downloaded.Count > 0)
                {
                    _import(new List<MacroPlan>(_downloaded));
                    _downloaded.Clear();
                }
            }
            finally
            {
                _operation = null;
                AccountControls.IsEnabled = true;
                CancelButton.Visibility = Visibility.Collapsed;
                RefreshAccount();
                _idle?.TrySetResult(); _idle = null;
            }
        }
    }
    private async Task Refresh(CancellationToken ct)
    {
        var ids = RemotePlans.SelectedItems.Cast<CloudPlanInfo>().Select(p => p.Id).ToHashSet();
        var result = await _client.List(ct);
        RemotePlans.ItemsSource = result.Plans;
        foreach (var plan in result.Plans.Where(p => ids.Contains(p.Id))) RemotePlans.SelectedItems.Add(plan);
        EmptyLabel.Text = "还没有云端方案";
        EmptyLabel.Visibility = result.Plans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusLabel.Text = $"云端共 {result.Plans.Count} 个方案。";
        UpdateCounts();
    }
    private async void Login_Click(object sender, RoutedEventArgs e) => await Authenticate(false);
    private async void Register_Click(object sender, RoutedEventArgs e) => await Authenticate(true);
    private async Task Authenticate(bool register)
    {
        string username = UsernameBox.Text.Trim(), password = PasswordBox.Password;
        if (register && ThemedDialog.Show($"创建账户“{username}”？请妥善保管密码；目前不提供邮箱找回。", "注册账户",
            MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await Run(async ct =>
        {
            await _client.Login(username, password, register, ct);
            _enteredPassword = password;
            _account.SavePassword(password);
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
            // Explicit logout must not be immediately undone by the saved password.
            _account.StopAutoLogin();
            _enteredPassword = "";
            try { await _client.Logout(ct); StatusLabel.Text = "已退出，自动登录已关闭；本地方案保留。取消“保存密码”可删除本机保存的密码。"; }
            catch
            {
                StatusLabel.Text = _client.Session == null
                    ? "已退出本机登录，自动登录已关闭；远端会话撤销未获确认。"
                    : "本机登录记录未能清除，请检查本地目录权限后重试。";
            }
            FillLogin();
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
            _enteredPassword = next;
            _account.SavePassword(next);
            OldPasswordBox.Clear(); NewPasswordBox.Clear(); PasswordForm.Visibility = Visibility.Collapsed;
            StatusLabel.Text = "密码已更新，其他设备需重新登录。";
        });
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Run(Refresh);
    private void SelectLocalAll_Click(object sender, RoutedEventArgs e) => LocalPlans.SelectAll();
    private void SelectRemoteAll_Click(object sender, RoutedEventArgs e) => RemotePlans.SelectAll();
    private async void UploadNew_Click(object sender, RoutedEventArgs e)
        => await Upload(LocalPlans.SelectedItems.Cast<MacroPlan>().ToList(), null);
    private async void UploadAll_Click(object sender, RoutedEventArgs e)
    {
        var plans = LocalPlans.Items.Cast<MacroPlan>().ToList();
        if (plans.Count == 0) { StatusLabel.Text = "没有可上传的本地方案。"; return; }
        if (ThemedDialog.Show($"将上传全部 {plans.Count} 个本地方案为新的云端方案，不覆盖已有同名方案。", "全部上传",
            MessageBoxButton.OKCancel) == MessageBoxResult.OK) await Upload(plans, null);
    }
    private async void UploadReplace_Click(object sender, RoutedEventArgs e)
    {
        if (RemotePlans.SelectedItems.Count != 1 || LocalPlans.SelectedItems.Count != 1)
        { StatusLabel.Text = "更新云端方案时，请各选择一个本地方案和云端方案。"; return; }
        var remote = (CloudPlanInfo)RemotePlans.SelectedItem;
        var local = (MacroPlan)LocalPlans.SelectedItem;
        if (ThemedDialog.Show($"将用“{local.Name}”更新云端“{remote.Name}”（v{remote.Revision}）。是否继续？", "更新云端方案",
            MessageBoxButton.OKCancel) == MessageBoxResult.OK) await Upload(new[] { local }, remote);
    }
    private void Report<T>(string operation, CloudBatchResult<T> result, string suffix = "")
    {
        StatusLabel.Text = operation + "：" + result.Summary + suffix;
        if (result.Failed.Count > 0)
        {
            StatusLabel.Text += "。" + result.Failed[0].Name + "：" + result.Failed[0].Message;
            StatusLabel.ToolTip = string.Join("\n", result.Failed.Select(f => f.Name + "：" + f.Message));
        }
    }
    private async Task Upload(IReadOnlyList<MacroPlan> plans, CloudPlanInfo? remote)
    {
        if (plans.Count == 0) { StatusLabel.Text = "请先选择本地方案。"; return; }
        await Run(async ct =>
        {
            var result = await CloudBatch.Run(plans, p => p.Name, async (local, token) =>
            {
                var snapshot = local.Clone();
                string payload = await Task.Run(() => CloudPackage.Create(snapshot), token);
                return await _client.Upload(remote?.Id ?? Guid.NewGuid().ToString("N"), remote?.Revision ?? 0, payload, token);
            }, ct, (i, name) => StatusLabel.Text = $"上传 {i}/{plans.Count}：{name}");
            string suffix = "";
            if (!ct.IsCancellationRequested && _client.Session != null)
                try { await Refresh(ct); } catch { suffix = "；列表刷新未完成，请手动刷新确认。"; }
            Report("上传", result, suffix);
        });
    }
    private async void Download_Click(object sender, RoutedEventArgs e)
        => await Download(RemotePlans.SelectedItems.Cast<CloudPlanInfo>().ToList());
    private async void DownloadAll_Click(object sender, RoutedEventArgs e) => await Download(null);
    private async Task Download(List<CloudPlanInfo>? selection)
    {
        if (selection?.Count == 0) { StatusLabel.Text = "请先选择云端方案。"; return; }
        await Run(async ct =>
        {
            if (selection == null) { await Refresh(ct); selection = RemotePlans.Items.Cast<CloudPlanInfo>().ToList(); }
            string owner = _client.Session!.UserId;
            var plans = selection.Where(p => !_downloadedVersions.Contains($"{owner}:{p.Id}:{p.Revision}")).ToList();
            if (plans.Count == 0) { StatusLabel.Text = "没有新的方案需要下载，已下载版本已添加到本地。"; return; }
            var result = await CloudBatch.Run(plans, p => p.Name, async (remote, token) =>
            {
                var response = await _client.Download(remote.Id, token);
                if (response.Metadata.Id != remote.Id) throw new System.IO.InvalidDataException("云端返回的方案标识不一致。");
                var ready = await Task.Run(() => CloudPackage.Read(response.Payload, response.Metadata.Sha256), token);
                token.ThrowIfCancellationRequested();
                string key = $"{owner}:{remote.Id}:{response.Metadata.Revision}";
                if (_downloadedVersions.Add(key)) _downloaded.Add(ready);
                return ready;
            }, ct, (i, name) => StatusLabel.Text = $"下载 {i}/{plans.Count}：{name}");
            Report("下载", result, $"。添加至本地 {_downloaded.Count} 个本地副本，再手动保存。");
        });
    }
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var plans = RemotePlans.SelectedItems.Cast<CloudPlanInfo>().ToList();
        if (plans.Count == 0) { StatusLabel.Text = "请先选择云端方案。"; return; }
        if (ThemedDialog.Show($"删除所选 {plans.Count} 个云端方案？本地副本不会被删除。", "删除云端方案", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await Run(async ct =>
        {
            var result = await CloudBatch.Run(plans, p => p.Name, async (plan, token) => { await _client.Delete(plan, token); return plan; }, ct);
            string suffix = "";
            if (!ct.IsCancellationRequested && _client.Session != null)
                try { await Refresh(ct); } catch { suffix = "；列表刷新未完成，请手动刷新。"; }
            Report("删除", result, suffix);
        });
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
}
