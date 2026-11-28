using System.Net.Http.Json;
using System.Text.Json;
using ClothingStore.Application.Services;
using ClothingStore.Domain.Entities;
using ClothingStore.Domain.Exceptions;
using ClothingStore.Infrastructure.Persistence;
using ClothingStore.Shared.Clients;
using ClothingStore.Shared.DTOs;
using ClothingStore.Shared.Helpers;

namespace appmaui.blazor.Services;

/// <summary>
/// Gateway administrativo para o aplicativo .NET MAUI.
/// Gerencia a sessão autenticada no SecureStorage do dispositivo, comunica-se com a ASP.NET Core Web API
/// e faz fallback instantâneo (sem bloqueio por timeout) para o banco de dados compartilhado quando a API não está rodando separadamente.
/// </summary>
public sealed class MauiAdminGateway
{
    private const string SessionStorageKey = "clothingstore_auth_session_v1";
    private const string ServerUrlPreferenceKey = "youlink_api_base_url_v1";
    private const string PendingAccountSyncPreferenceKey = "youlink_pending_account_sync_v1";
    private const string PendingCloudAccountSyncPreferenceKey = "youlink_pending_cloud_account_v1";
    private const string PendingPlanOrderPreferenceKey = "youlink_pending_plan_order_v1";
    private const string GeminiApiKeyPreferenceKey = "youlink_gemini_api_key_v1";
    private sealed record PersistedAuthSession(LoginResponse Login, string? WorkspaceId);
    private static string ResolveCurrentClientAppVersion()
    {
        string? appInfoVersion = null;
        try
        {
            appInfoVersion = AppInfo.Current.VersionString;
        }
        catch
        {
        }

        return AppUpdateCatalog.ResolveEffectiveCurrentVersion(
            typeof(MauiAdminGateway).Assembly,
            appInfoVersion,
            AppUpdateCatalog.CurrentAppVersion);
    }

    private static readonly HttpClient FallbackDnsHttpClient = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly HttpClient RemotePlatformBillingHttpClient = new() { Timeout = TimeSpan.FromSeconds(65) };

    private readonly AdminApiClient _apiClient;
    private readonly AuthService _authService;
    private readonly ProductManagementService _productService;
    private readonly StockManagementService _stockService;
    private readonly EmployeeAndSettingsService _employeeAndSettingsService;
    private readonly GoogleCloudSyncService? _cloudSyncService;
    private readonly OrderAndShippingService? _orderAndShippingService;
    private readonly PlatformSubscriptionService? _subscriptionService;
    private readonly SwitchableClothingStoreRepository? _workspaceRepository;

    private DateTimeOffset _skipRemoteApiUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _hubOnlySkipRemoteUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _lastCentralCatalogCheckAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastOrdersCloudPullAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastCloudPlanSyncAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastBackgroundStorePullAt = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _cloudPlanSyncLock = new(1, 1);
    private bool _cloudEmailVerifiedKnown;
    private bool _isCloudEmailVerified = true;

    public bool NeedsCloudEmailVerification =>
        IsAuthenticated &&
        !HasCustomServerUrl &&
        _cloudEmailVerifiedKnown &&
        !_isCloudEmailVerified &&
        !string.IsNullOrWhiteSpace(CurrentEmployee?.Email) &&
        CurrentEmployee.Email.Contains('@', StringComparison.Ordinal);

    private void SetCachedCloudEmailVerified(bool isVerified)
    {
        _cloudEmailVerifiedKnown = true;
        _isCloudEmailVerified = isVerified;
        try
        {
            var ws = string.IsNullOrWhiteSpace(CurrentWorkspaceId) ? "default" : CurrentWorkspaceId;
            Preferences.Default.Set($"youlink_cloud_email_verified_{ws}", isVerified ? "1" : "0");
        }
        catch
        {
        }
    }

    private void LoadCachedCloudEmailVerifiedForCurrentWorkspace()
    {
        try
        {
            var ws = string.IsNullOrWhiteSpace(CurrentWorkspaceId) ? "default" : CurrentWorkspaceId;
            var raw = Preferences.Default.Get($"youlink_cloud_email_verified_{ws}", string.Empty);
            if (raw == "1")
            {
                _cloudEmailVerifiedKnown = true;
                _isCloudEmailVerified = true;
            }
            else if (raw == "0")
            {
                _cloudEmailVerifiedKnown = true;
                _isCloudEmailVerified = false;
            }
            else
            {
                _cloudEmailVerifiedKnown = false;
                _isCloudEmailVerified = true;
            }
        }
        catch
        {
            _cloudEmailVerifiedKnown = false;
            _isCloudEmailVerified = true;
        }
    }

    // Cache leve em memória para trocar de aba sem sumir/piscar dados na tela
    public DashboardSummaryDto? CachedDashboardSummary { get; private set; }
    public PublicStoreSettingsDto? CachedPublicStore { get; private set; }
    public SalesReportDto? CachedSalesReport { get; private set; }
    public IReadOnlyList<CategoryDto>? CachedCategories { get; private set; }
    public IReadOnlyList<ProductDetailDto>? CachedProducts { get; private set; }
    public IReadOnlyList<StoreOrderDto>? CachedOrders { get; private set; }
    public AdminStoreSettingsDto? CachedAdminSettings { get; private set; }

    public void UpdateDashboardCache(
        DashboardSummaryDto? summary,
        PublicStoreSettingsDto? publicStore,
        SalesReportDto? salesReport)
    {
        if (summary is not null) CachedDashboardSummary = summary;
        if (publicStore is not null) CachedPublicStore = publicStore;
        if (salesReport is not null) CachedSalesReport = salesReport;
    }

    public void UpdateCatalogCache(
        IReadOnlyList<CategoryDto>? categories,
        IReadOnlyList<ProductDetailDto>? products)
    {
        if (categories is not null) CachedCategories = categories;
        if (products is not null) CachedProducts = products;
    }

    public void UpdateOrdersCache(IReadOnlyList<StoreOrderDto>? orders)
    {
        if (orders is not null) CachedOrders = orders;
    }

    public void UpdateAdminSettingsCache(AdminStoreSettingsDto? settings)
    {
        if (settings is not null) CachedAdminSettings = settings;
    }

    public void InvalidateUiCache()
    {
        CachedDashboardSummary = null;
        CachedPublicStore = null;
        CachedSalesReport = null;
        CachedCategories = null;
        CachedProducts = null;
        CachedOrders = null;
        CachedAdminSettings = null;
    }

    private void NotifyStoreDataMutated()
    {
        CachedDashboardSummary = null;
        CachedProducts = null;
        CachedCategories = null;
        StoreDataChanged?.Invoke();
    }

    public EmployeeProfileDto? CurrentEmployee { get; private set; }
    public string? AccessToken { get; private set; }
    public bool IsAuthenticated => CurrentEmployee is not null && CurrentEmployee.IsActive;
    public bool IsAdmin => CurrentEmployee?.IsAdmin ?? false;
    public bool CanManageProducts => IsAdmin || (CurrentEmployee?.CanManageProducts ?? false);
    public bool CanManageStock => IsAdmin || (CurrentEmployee?.CanManageStock ?? false);
    public bool HasCustomServerUrl { get; private set; }
    public bool LastAccountActionWasLocalOnly { get; private set; }
    public int LastSyncedAccountsCount { get; private set; }
    public string? LastSyncedAccountsMessage { get; private set; }
    public string CurrentWorkspaceId =>
        _workspaceRepository?.ActiveWorkspaceId ?? SwitchableClothingStoreRepository.DefaultWorkspaceId;
    private bool IsIsolatedSecondaryWorkspace =>
        _workspaceRepository is not null && !_workspaceRepository.IsDefaultWorkspace;
    public bool IsRemoteApiOnline => DateTimeOffset.UtcNow >= _skipRemoteApiUntil;
    public string? LatestAdminCentralServerUrl { get; private set; }
    public PlatformPlanCatalogDto? LatestPlatformCatalog { get; private set; }
    public string CurrentServerUrl => _apiClient.CurrentBaseAddress ?? string.Empty;
    public ApiCompatibilityStatusDto? LatestCompatibilityStatus { get; private set; }

    public event Action? AuthStateChanged;
    public event Action<AdminStoreSettingsDto>? PlanEntitlementActivated;
    public event Action? PlanPopupNoticeChanged;
    public event Action? RemoteConfigChanged;
    public event Action? StoreDataChanged;
    public event Action? SettingsHubRequested;
    public event Action? ProductsRootRequested;

    public void RequestSettingsHub() => SettingsHubRequested?.Invoke();
    public void RequestProductsRoot() => ProductsRootRequested?.Invoke();

    public RemoteFeatureConfigDto? LatestRemoteConfig { get; private set; }
    private readonly GeminiProductAssistantService _aiAssistant;

    private readonly HashSet<string> _shownSessionPopupSignatures = new(StringComparer.OrdinalIgnoreCase);
    public UserPlanStatusPopupNotice? ActivePlanPopupNotice { get; private set; }

    public void DismissPlanPopupNotice()
    {
        ActivePlanPopupNotice = null;
        PlanPopupNoticeChanged?.Invoke();
    }

    public MauiAdminGateway(
        AdminApiClient apiClient,
        AuthService authService,
        ProductManagementService productService,
        StockManagementService stockService,
        EmployeeAndSettingsService employeeAndSettingsService,
        GoogleCloudSyncService? cloudSyncService = null,
        OrderAndShippingService? orderAndShippingService = null,
        PlatformSubscriptionService? subscriptionService = null,
        SwitchableClothingStoreRepository? workspaceRepository = null,
        GeminiProductAssistantService? aiAssistant = null)
    {
        _apiClient = apiClient;
        _authService = authService;
        _productService = productService;
        _stockService = stockService;
        _employeeAndSettingsService = employeeAndSettingsService;
        _cloudSyncService = cloudSyncService;
        _orderAndShippingService = orderAndShippingService;
        _subscriptionService = subscriptionService;
        _workspaceRepository = workspaceRepository;
        _aiAssistant = aiAssistant ?? new GeminiProductAssistantService(RemotePlatformBillingHttpClient);

        LoadSavedServerUrl();
    }

    private string ResolveWorkspacePreferenceKey(string baseKey) =>
        _workspaceRepository is not null
            ? _workspaceRepository.ResolveScopedPreferenceKey(baseKey)
            : baseKey;

    private void RefreshActiveWorkspaceState(bool resetCloudStatus = true)
    {
        _skipRemoteApiUntil = DateTimeOffset.MinValue;
        _hubOnlySkipRemoteUntil = DateTimeOffset.MinValue;
        _hubOnlySkipRemoteUntil = DateTimeOffset.MinValue;
        _lastCentralCatalogCheckAt = DateTimeOffset.MinValue;
        _lastOrdersCloudPullAt = DateTimeOffset.MinValue;
        _lastCloudPlanSyncAt = DateTimeOffset.MinValue;
        _lastBackgroundStorePullAt = DateTimeOffset.MinValue;
        InvalidateUiCache();
        LatestAdminCentralServerUrl = null;
        LatestPlatformCatalog = null;
        LatestCompatibilityStatus = null;
        LastSyncedAccountsCount = 0;
        LastSyncedAccountsMessage = null;

        _apiClient.UpdateBaseAddress(null);
        HasCustomServerUrl = false;
        LoadSavedServerUrl();

        if (resetCloudStatus)
        {
            _cloudSyncService?.ResetTransientSyncStatus();
        }
    }

    private void LoadSavedServerUrl()
    {
        try
        {
            var savedUrl = Preferences.Default.Get(ResolveWorkspacePreferenceKey(ServerUrlPreferenceKey), string.Empty);
            if (!string.IsNullOrWhiteSpace(savedUrl) && _apiClient.UpdateBaseAddress(savedUrl))
            {
                HasCustomServerUrl = true;
            }
        }
        catch
        {
        }
    }

    public async Task<(bool Reachable, string NormalizedUrl, string? StoreName, string? ErrorMessage)> ConfigureServerUrlAsync(
        string? rawUrl,
        CancellationToken ct = default)
    {
        _skipRemoteApiUntil = DateTimeOffset.MinValue;
        _hubOnlySkipRemoteUntil = DateTimeOffset.MinValue;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            _apiClient.UpdateBaseAddress(null);
            HasCustomServerUrl = false;
            try
            {
                Preferences.Default.Remove(ResolveWorkspacePreferenceKey(ServerUrlPreferenceKey));
            }
            catch
            {
            }

            var defaultTest = await _apiClient.TestServerConnectionAsync(null, ct);
            if (!defaultTest.Reachable)
                _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
            else
                await TrySyncLocalAccountsQuietlyAsync(ct);

            AuthStateChanged?.Invoke();
            return defaultTest;
        }

        var probe = await _apiClient.TestServerConnectionAsync(rawUrl, ct);
        if (_apiClient.UpdateBaseAddress(probe.NormalizedUrl))
        {
            HasCustomServerUrl = true;
            try
            {
                Preferences.Default.Set(ResolveWorkspacePreferenceKey(ServerUrlPreferenceKey), probe.NormalizedUrl);
            }
            catch
            {
            }
        }

        if (!probe.Reachable)
        {
            _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
        }
        else
        {
            await TrySyncLocalAccountsQuietlyAsync(ct);
        }

        AuthStateChanged?.Invoke();
        return probe;
    }

    private bool GetWorkspaceFlag(string baseKey)
    {
        try
        {
            return Preferences.Default.Get(ResolveWorkspacePreferenceKey(baseKey), false);
        }
        catch
        {
            return false;
        }
    }

    private void SetWorkspaceFlag(string baseKey, bool enabled)
    {
        try
        {
            var key = ResolveWorkspacePreferenceKey(baseKey);
            if (enabled)
                Preferences.Default.Set(key, true);
            else
                Preferences.Default.Remove(key);
        }
        catch
        {
        }
    }

    private bool GetPendingAccountSync() => GetWorkspaceFlag(PendingAccountSyncPreferenceKey);
    private void SetPendingAccountSync(bool pending) => SetWorkspaceFlag(PendingAccountSyncPreferenceKey, pending);
    private bool GetPendingCloudAccountSync() => GetWorkspaceFlag(PendingCloudAccountSyncPreferenceKey);
    private void SetPendingCloudAccountSync(bool pending) => SetWorkspaceFlag(PendingCloudAccountSyncPreferenceKey, pending);

    private async Task<SyncLocalAccountsResultDto?> TrySyncLocalAccountsQuietlyAsync(CancellationToken ct = default)
    {
        try
        {
            return await PushLocalAccountsToServerAsync(ct);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Envia todas as contas locais deste aparelho para o servidor central / Receptor LAN do YouLink Admin.
    /// Idempotente: contas já existentes no destino são preservadas sem alteração.
    /// </summary>
    public async Task<SyncLocalAccountsResultDto> PushLocalAccountsToServerAsync(CancellationToken ct = default)
    {
        var employees = await _employeeAndSettingsService.GetEmployeesAsync(ct);
        var adminStore = await _employeeAndSettingsService.GetAdminStoreSettingsAsync(ct);
        var storeName = string.IsNullOrWhiteSpace(adminStore.StoreName) ? null : adminStore.StoreName.Trim();

        var items = employees
            .Select(e => new SyncLocalAccountItemDto(
                FullName: e.FullName,
                Username: e.Username,
                Email: e.Email,
                Phone: e.Phone,
                IsActive: e.IsActive,
                StoreName: storeName))
            .Take(PlatformAccountSyncProcessor.MaxBatchSize)
            .ToList();

        if (items.Count == 0 && CurrentEmployee is not null)
        {
            items.Add(new SyncLocalAccountItemDto(
                FullName: CurrentEmployee.FullName,
                Username: CurrentEmployee.Username,
                Email: CurrentEmployee.Email,
                Phone: CurrentEmployee.Phone,
                IsActive: CurrentEmployee.IsActive,
                StoreName: storeName));
        }

        if (items.Count == 0)
        {
            LastSyncedAccountsCount = 0;
            LastSyncedAccountsMessage = "Nenhuma conta local encontrada neste dispositivo para enviar.";
            SetPendingAccountSync(false);
            return new SyncLocalAccountsResultDto(0, 0, LastSyncedAccountsMessage);
        }

        var result = await _apiClient.SyncLocalAccountsAsync(new SyncLocalAccountsRequest(items), ct: ct);
        LastSyncedAccountsCount = result.ImportedCount;
        LastSyncedAccountsMessage = result.Message;
        SetPendingAccountSync(false);
        return result;
    }

    public async Task<ApiCompatibilityStatusDto?> RefreshCompatibilityAsync(CancellationToken ct = default)
    {
        if (!ShouldTryRemoteApi)
            return LatestCompatibilityStatus;

        try
        {
            var status = await _apiClient.GetCompatibilityStatusAsync(ResolveCurrentClientAppVersion(), ct);
            if (status is not null)
            {
                LatestCompatibilityStatus = status;
                AuthStateChanged?.Invoke();
            }
            return status;
        }
        catch
        {
            return null;
        }
    }

    private bool ShouldTryRemoteApi =>
        DateTimeOffset.UtcNow >= _skipRemoteApiUntil &&
        (!IsIsolatedSecondaryWorkspace || HasCustomServerUrl);

    private static bool IsConnectionOrTimeoutError(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or OperationCanceledException or TimeoutException;

    private static bool IsEndpointUnavailableOnHubError(Exception ex) =>
        AdminApiClient.IsEndpointUnavailableError(ex);

    private async Task<T> ExecuteWithFallbackAsync<T>(
        Func<Task<T>> remoteCall,
        Func<Task<T>> localFallback)
    {
        if (ShouldTryRemoteApi && DateTimeOffset.UtcNow >= _hubOnlySkipRemoteUntil)
        {
            try
            {
                return await remoteCall();
            }
            catch (Exception ex) when (IsConnectionOrTimeoutError(ex))
            {
                // Marca a API remota como offline por 60 segundos para evitar esperas de timeout a cada clique
                _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
            }
            catch (Exception ex) when (IsEndpointUnavailableOnHubError(ex))
            {
                // O servidor conectado atua como hub central e não expõe endpoints de loja única ->
                // lembra por 10 minutos para evitar 404 lento a cada troca de aba ou salvamento.
                _hubOnlySkipRemoteUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            }
        }

        return await localFallback();
    }

    private Task ExecuteWithFallbackAsync(
        Func<Task> remoteCall,
        Func<Task> localFallback) =>
        ExecuteWithFallbackAsync<bool>(
            async () =>
            {
                await remoteCall();
                return true;
            },
            async () =>
            {
                await localFallback();
                return true;
            });

    private static readonly Guid LegacyDefaultAdminUserId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");

    private static bool IsLegacyDefaultAdminProfile(EmployeeProfileDto? profile) =>
        profile is not null &&
        (profile.UserId == LegacyDefaultAdminUserId ||
         string.Equals(profile.Email, "admin", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(profile.Username, "admin", StringComparison.OrdinalIgnoreCase));

    public async Task TryRestoreSessionAsync()
    {
        if (IsAuthenticated)
            return;

        try
        {
            var rawJson = await SecureStorage.Default.GetAsync(SessionStorageKey);
            if (string.IsNullOrWhiteSpace(rawJson))
                rawJson = Preferences.Default.Get(SessionStorageKey + "_fallback", string.Empty);
            if (string.IsNullOrWhiteSpace(rawJson))
                return;

            string? persistedWorkspaceId = null;
            LoginResponse? saved = null;

            try
            {
                var wrapper = JsonSerializer.Deserialize<PersistedAuthSession>(rawJson);
                if (wrapper?.Login is not null)
                {
                    saved = wrapper.Login;
                    persistedWorkspaceId = wrapper.WorkspaceId;
                }
            }
            catch
            {
            }

            saved ??= JsonSerializer.Deserialize<LoginResponse>(rawJson);
            if (saved is null || saved.ExpiresAt <= DateTimeOffset.UtcNow || IsLegacyDefaultAdminProfile(saved.Employee))
            {
                ClearSavedSession();
                return;
            }

            if (_workspaceRepository is not null)
            {
                await _workspaceRepository.SwitchToWorkspaceByIdAsync(
                    persistedWorkspaceId,
                    saved.Employee.UserId,
                    saved.Employee.Email);
                RefreshActiveWorkspaceState(resetCloudStatus: true);
            }

            _apiClient.SetSession(saved.AccessToken, saved.Employee);
            var freshProfile = await ExecuteWithFallbackAsync(
                () => _apiClient.RefreshProfileAsync(),
                async () =>
                {
                    try
                    {
                        return await _authService.GetCurrentProfileAsync(saved.Employee.UserId);
                    }
                    catch
                    {
                        return saved.Employee;
                    }
                });

            if (IsLegacyDefaultAdminProfile(freshProfile))
            {
                Logout();
                return;
            }

            AccessToken = saved.AccessToken;
            CurrentEmployee = freshProfile;
            _apiClient.SetSession(saved.AccessToken, freshProfile);
            AuthStateChanged?.Invoke();

            if (GetPendingAccountSync())
            {
                _ = TrySyncLocalAccountsQuietlyAsync();
            }

            if (GetPendingCloudAccountSync())
            {
                _ = SyncActiveAccountToCloudBestEffortAsync();
            }

            _ = RefreshPlanFromCentralCloudBestEffortAsync(forceRefresh: false);
            _ = PullStoreSnapshotFromCentralCloudBestEffortAsync(forceOverwriteLocal: false);
        }
        catch
        {
        }
    }

    public async Task<AuthSetupStatusDto> GetSetupStatusAsync()
    {
        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            var localStatus = await _authService.GetSetupStatusAsync();
            if (!localStatus.RequiresInitialSetup)
                return localStatus;

            var anyIndexed = await _workspaceRepository.HasAnyIndexedAccountAsync();
            if (anyIndexed)
                return new AuthSetupStatusDto(RequiresInitialSetup: false);

            return localStatus;
        }

        return await ExecuteWithFallbackAsync(
            () => _apiClient.GetSetupStatusAsync(),
            () => _authService.GetSetupStatusAsync());
    }

    public async Task<SendEmailOtpResponse> SendRegisterEmailOtpAsync(
        CloudRegisterSendOtpRequest request,
        CancellationToken ct = default)
    {
        var baseUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            baseUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
            using var resp = await client.PostAsJsonAsync(
                $"{baseUrl.TrimEnd('/')}/api/cloud/accounts/register/send-code",
                request,
                ct);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Compatibilidade transitória caso o servidor ainda esteja subindo o deploy novo:
                // dispara o código diretamente pelo endpoint padrão de OTP com purpose = account_register.
                using var fallbackResp = await client.PostAsJsonAsync(
                    $"{baseUrl.TrimEnd('/')}/api/cloud/email-otp/send",
                    new SendEmailOtpRequest(
                        Email: request.Email.Trim(),
                        Purpose: "account_register",
                        ContextLabel: "confirmação de nova conta YouLink"),
                    ct);

                if (!fallbackResp.IsSuccessStatusCode)
                {
                    var fbErr = await TryReadErrorMessageAsync(fallbackResp, ct)
                        ?? "Não foi possível enviar o código de verificação para este e-mail.";
                    throw new DomainException(fbErr);
                }

                var fbDto = await fallbackResp.Content.ReadFromJsonAsync<SendEmailOtpResponse>(cancellationToken: ct);
                if (fbDto is null || !fbDto.Sent)
                    throw new DomainException(fbDto?.Message ?? "Não foi possível enviar o código de verificação agora.");

                return fbDto;
            }

            if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                var conflictErr = await TryReadErrorMessageAsync(resp, ct)
                    ?? "Já existe uma conta cadastrada com este e-mail ou usuário. Use a aba 'Entrar'.";
                throw new DomainException(conflictErr);
            }

            if ((int)resp.StatusCode == 429)
            {
                var rateErr = await TryReadErrorMessageAsync(resp, ct)
                    ?? "Muitas solicitações seguidas. Aguarde um minuto e tente novamente.";
                throw new DomainException(rateErr);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var errMsg = await TryReadErrorMessageAsync(resp, ct)
                    ?? "Verifique os dados informados para receber o código por e-mail.";
                throw new DomainException(errMsg);
            }

            var dto = await resp.Content.ReadFromJsonAsync<SendEmailOtpResponse>(cancellationToken: ct);
            if (dto is null || !dto.Sent)
                throw new DomainException(dto?.Message ?? "Não foi possível enviar o código de verificação para este e-mail.");

            return dto;
        }
        catch (DomainException)
        {
            throw;
        }
        catch
        {
            throw new DomainException(
                "Não foi possível conectar ao servidor YouLink para enviar o código de 6 dígitos ao seu e-mail. Verifique sua conexão com a internet e tente novamente.");
        }
    }

    public async Task<LoginResponse> RegisterUserAccountAsync(RegisterUserAccountRequest request)
    {
        var otpDigits = new string((request.EmailOtpCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (!HasCustomServerUrl && otpDigits.Length != 6)
        {
            throw new DomainException("Digite o código de verificação de 6 dígitos enviado para o seu e-mail para concluir a criação da conta.");
        }

        if (_workspaceRepository is not null)
        {
            // Verifica primeiro na nuvem se este e-mail ou nome de usuário já existe em outro aparelho
            // para impedir contas duplicadas com o mesmo e-mail e obter o CloudSessionToken.
            var issuedCloudToken = await EnsureCloudAccountRegisteredOrThrowAsync(request);

            var provisioned = await _workspaceRepository.ProvisionIsolatedWorkspaceForNewAccountAsync(
                request.Email,
                request.Username);

            try
            {
                RefreshActiveWorkspaceState(resetCloudStatus: true);
                if (!string.IsNullOrWhiteSpace(issuedCloudToken))
                {
                    GoogleCloudSyncService.SaveCachedCloudSessionToken(issuedCloudToken, CurrentWorkspaceId);
                }
                var localResp = await _authService.RegisterUserAccountAsync(request);
                _apiClient.SetSession(localResp.AccessToken, localResp.Employee);

                LastAccountActionWasLocalOnly = !IsIsolatedSecondaryWorkspace && !ShouldTryRemoteApi;
                if (!IsIsolatedSecondaryWorkspace)
                {
                    SetPendingAccountSync(true);
                    _ = TrySyncLocalAccountsQuietlyAsync();
                }

                await PersistSessionAsync(localResp, deferBackgroundCloudSync: true);
                await WaitBrieflyForPlanSyncOnLoginAsync();
                return localResp;
            }
            catch
            {
                await _workspaceRepository.RollbackProvisionedWorkspaceAsync(
                    provisioned,
                    request.Email,
                    request.Username);
                RefreshActiveWorkspaceState(resetCloudStatus: true);
                throw;
            }
        }

        var usedFallback = false;
        var response = await ExecuteWithFallbackAsync(
            async () =>
            {
                var remoteResp = await _apiClient.RegisterUserAccountAsync(request);
                LastAccountActionWasLocalOnly = false;
                return remoteResp;
            },
            async () =>
            {
                usedFallback = true;
                var localResp = await _authService.RegisterUserAccountAsync(request);
                _apiClient.SetSession(localResp.AccessToken, localResp.Employee);
                return localResp;
            });

        if (usedFallback)
        {
            LastAccountActionWasLocalOnly = true;
            SetPendingAccountSync(true);
        }
        else if (GetPendingAccountSync())
        {
            _ = TrySyncLocalAccountsQuietlyAsync();
        }

        await PersistSessionAsync(response, deferBackgroundCloudSync: true);
        await WaitBrieflyForPlanSyncOnLoginAsync();
        return response;
    }

    public async Task<LoginResponse> RegisterInitialAdminByEmailAsync(RegisterInitialAdminRequest request)
    {
        var response = await ExecuteWithFallbackAsync(
            () => _apiClient.RegisterInitialAdminByEmailAsync(request),
            async () =>
            {
                var localResp = await _authService.RegisterInitialAdminByEmailAsync(request);
                _apiClient.SetSession(localResp.AccessToken, localResp.Employee);
                return localResp;
            });

        await PersistSessionAsync(response);
        return response;
    }

    private async Task SwitchWorkspaceForIdentifierAsync(string? loginOrEmail)
    {
        if (_workspaceRepository is null || string.IsNullOrWhiteSpace(loginOrEmail))
            return;

        var matchedWorkspace = await _workspaceRepository.SwitchToWorkspaceForAccountAsync(loginOrEmail);
        if (!string.IsNullOrWhiteSpace(matchedWorkspace))
        {
            RefreshActiveWorkspaceState(resetCloudStatus: IsAuthenticated);
        }
        else if (!_workspaceRepository.IsDefaultWorkspace)
        {
            _workspaceRepository.ResetToDefaultWorkspace();
            RefreshActiveWorkspaceState(resetCloudStatus: IsAuthenticated);
        }
    }

    public async Task<LoginChallengeResponse> LoginWithChallengeAsync(LoginRequest request, bool rememberMe = true)
    {
        var normalizedLogin = (request.Email ?? string.Empty).Trim();
        var cleanRequest = new LoginRequest(normalizedLogin, request.Password ?? string.Empty);

        await SwitchWorkspaceForIdentifierAsync(cleanRequest.Email);

        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            LoginChallengeResponse localChallenge;
            var importedFromCloud = false;
            try
            {
                localChallenge = await _authService.LoginWithChallengeAsync(cleanRequest);
            }
            catch (DomainException)
            {
                importedFromCloud = await TryVerifyAndImportAccountFromCentralCloudAsync(cleanRequest);
                if (!importedFromCloud)
                {
                    throw;
                }

                await SwitchWorkspaceForIdentifierAsync(cleanRequest.Email);
                localChallenge = await _authService.LoginWithChallengeAsync(cleanRequest);
            }

            LastAccountActionWasLocalOnly = !importedFromCloud;
            if (!localChallenge.RequiresTwoFactor && localChallenge.AuthResult is not null)
            {
                _apiClient.SetSession(localChallenge.AuthResult.AccessToken, localChallenge.AuthResult.Employee);
                await PersistSessionAsync(localChallenge.AuthResult, rememberMe, deferBackgroundCloudSync: true);
                if (!importedFromCloud && string.IsNullOrWhiteSpace(GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId)))
                {
                    await TryAcquireCloudSessionTokenBestEffortAsync(cleanRequest);
                }
                await WaitBrieflyForPlanSyncOnLoginAsync();
            }
            return localChallenge;
        }

        var usedFallback = false;
        var challenge = await ExecuteWithFallbackAsync(
            async () =>
            {
                var remoteChallenge = await _apiClient.LoginWithChallengeAsync(request);
                LastAccountActionWasLocalOnly = false;
                return remoteChallenge;
            },
            async () =>
            {
                usedFallback = true;
                var localChallenge = await _authService.LoginWithChallengeAsync(request);
                if (!localChallenge.RequiresTwoFactor && localChallenge.AuthResult is not null)
                {
                    _apiClient.SetSession(localChallenge.AuthResult.AccessToken, localChallenge.AuthResult.Employee);
                }
                return localChallenge;
            });

        if (usedFallback)
            LastAccountActionWasLocalOnly = true;

        if (!challenge.RequiresTwoFactor && challenge.AuthResult is not null)
        {
            await PersistSessionAsync(challenge.AuthResult, rememberMe, deferBackgroundCloudSync: true);
            await WaitBrieflyForPlanSyncOnLoginAsync();
        }
        return challenge;
    }

    public async Task<LoginResponse> VerifyTwoFactorLoginAsync(VerifyTwoFactorLoginRequest request, bool rememberMe = true)
    {
        await SwitchWorkspaceForIdentifierAsync(request.Email);

        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            var localResp = await _authService.VerifyTwoFactorLoginAsync(request);
            LastAccountActionWasLocalOnly = true;
            _apiClient.SetSession(localResp.AccessToken, localResp.Employee);
            await PersistSessionAsync(localResp, rememberMe, deferBackgroundCloudSync: true);
            await WaitBrieflyForPlanSyncOnLoginAsync();
            return localResp;
        }

        var usedFallback = false;
        var response = await ExecuteWithFallbackAsync(
            async () =>
            {
                var remoteResp = await _apiClient.VerifyTwoFactorLoginAsync(request);
                LastAccountActionWasLocalOnly = false;
                return remoteResp;
            },
            async () =>
            {
                usedFallback = true;
                var localResp = await _authService.VerifyTwoFactorLoginAsync(request);
                _apiClient.SetSession(localResp.AccessToken, localResp.Employee);
                return localResp;
            });

        if (usedFallback)
            LastAccountActionWasLocalOnly = true;

        await PersistSessionAsync(response, rememberMe, deferBackgroundCloudSync: true);
        await WaitBrieflyForPlanSyncOnLoginAsync();
        return response;
    }

    public async Task<LoginResponse> LoginAsync(LoginRequest request, bool rememberMe = true)
    {
        await SwitchWorkspaceForIdentifierAsync(request.Email);

        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            var localResp = await _authService.LoginAsync(request);
            LastAccountActionWasLocalOnly = true;
            _apiClient.SetSession(localResp.AccessToken, localResp.Employee);
            await PersistSessionAsync(localResp, rememberMe, deferBackgroundCloudSync: true);
            await WaitBrieflyForPlanSyncOnLoginAsync();
            return localResp;
        }

        var response = await ExecuteWithFallbackAsync(
            () => _apiClient.LoginAsync(request),
            async () =>
            {
                var localResp = await _authService.LoginAsync(request);
                _apiClient.SetSession(localResp.AccessToken, localResp.Employee);
                return localResp;
            });

        await PersistSessionAsync(response, rememberMe, deferBackgroundCloudSync: true);
        await WaitBrieflyForPlanSyncOnLoginAsync();
        return response;
    }

    public async Task<RequestEmailLoginCodeResponse> RequestEmailLoginCodeAsync(RequestEmailLoginCodeRequest request)
    {
        await SwitchWorkspaceForIdentifierAsync(request.Email);
        return await ExecuteWithFallbackAsync(
            () => _apiClient.RequestEmailLoginCodeAsync(request),
            () => _authService.RequestEmailLoginCodeAsync(request));
    }

    public async Task<LoginResponse> LoginWithEmailCodeAsync(VerifyEmailLoginCodeRequest request, bool rememberMe = true)
    {
        await SwitchWorkspaceForIdentifierAsync(request.Email);

        var response = await ExecuteWithFallbackAsync(
            () => _apiClient.LoginWithEmailCodeAsync(request),
            async () =>
            {
                var localResp = await _authService.LoginWithEmailCodeAsync(request);
                _apiClient.SetSession(localResp.AccessToken, localResp.Employee);
                return localResp;
            });

        await PersistSessionAsync(response, rememberMe, deferBackgroundCloudSync: true);
        await WaitBrieflyForPlanSyncOnLoginAsync();
        return response;
    }

    private async Task PersistSessionAsync(LoginResponse response, bool rememberMe = true, bool deferBackgroundCloudSync = false)
    {
        if (_workspaceRepository is not null)
        {
            await _workspaceRepository.IndexAccountAsync(
                CurrentWorkspaceId,
                response.Employee.Email,
                response.Employee.Username);
        }

        AccessToken = response.AccessToken;
        CurrentEmployee = response.Employee;

        try
        {
            if (rememberMe)
            {
                var serialized = JsonSerializer.Serialize(new PersistedAuthSession(response, CurrentWorkspaceId));
                try
                {
                    await SecureStorage.Default.SetAsync(SessionStorageKey, serialized);
                }
                catch
                {
                }
                Preferences.Default.Set(SessionStorageKey + "_fallback", serialized);
            }
            else
            {
                ClearSavedSession();
            }
        }
        catch
        {
        }

        AuthStateChanged?.Invoke();

        if (_workspaceRepository is not null)
        {
            SetPendingCloudAccountSync(true);
            if (!deferBackgroundCloudSync)
            {
                _ = SyncAccountByUserIdToCloudAsync(response.Employee.UserId);
            }
        }
    }

    private static void ClearSavedSession()
    {
        try
        {
            try
            {
                SecureStorage.Default.Remove(SessionStorageKey);
            }
            catch
            {
            }
            Preferences.Default.Remove(SessionStorageKey + "_fallback");
        }
        catch
        {
        }
    }

    public void Logout()
    {
        AccessToken = null;
        CurrentEmployee = null;
        _cloudEmailVerifiedKnown = false;
        _isCloudEmailVerified = true;
        _lastCloudPlanSyncAt = DateTimeOffset.MinValue;
        _shownSessionPopupSignatures.Clear();
        ActivePlanPopupNotice = null;
        _apiClient.ClearSession();
        ClearSavedSession();
        RefreshActiveWorkspaceState(resetCloudStatus: true);
        PlanPopupNoticeChanged?.Invoke();
        AuthStateChanged?.Invoke();
    }

    private async Task<string?> EnsureCloudAccountRegisteredOrThrowAsync(
        RegisterUserAccountRequest request,
        CancellationToken ct = default)
    {
        if (HasCustomServerUrl)
            return null;

        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
            using var resp = await client.PostAsJsonAsync(
                $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/register",
                request,
                ct);

            if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                var errMsg = await TryReadErrorMessageAsync(resp, ct)
                    ?? "Já existe uma conta cadastrada com este e-mail ou usuário. Use a aba 'Entrar' ou recupere sua senha.";
                throw new DomainException(errMsg);
            }

            if ((int)resp.StatusCode == 429)
            {
                var errMsg = await TryReadErrorMessageAsync(resp, ct)
                    ?? "Muitas tentativas em sequência. Aguarde um minuto e tente novamente.";
                throw new DomainException(errMsg);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var errMsg = await TryReadErrorMessageAsync(resp, ct)
                    ?? ((int)resp.StatusCode >= 500
                        ? "O servidor YouLink está temporariamente indisponível para confirmar seu e-mail por código de 6 dígitos. Tente novamente em alguns segundos."
                        : "Verifique os dados informados para criar a conta.");
                throw new DomainException(errMsg);
            }

            var verified = await resp.Content.ReadFromJsonAsync<CloudVerifyLoginResponseDto>(cancellationToken: ct);
            SetCachedCloudEmailVerified(true);
            return verified?.CloudSessionToken ?? verified?.Account?.CloudSessionToken;
        }
        catch (DomainException)
        {
            throw;
        }
        catch
        {
            // Segurança: nunca cria conta apenas no aparelho sem confirmar o código OTP na nuvem.
            throw new DomainException(
                "Não foi possível conectar ao servidor YouLink para enviar ou confirmar o código de 6 dígitos do seu e-mail. Verifique sua conexão com a internet e tente novamente.");
        }
    }

    private async Task TryAcquireCloudSessionTokenBestEffortAsync(LoginRequest cleanRequest, CancellationToken ct = default)
    {
        if (HasCustomServerUrl || string.IsNullOrWhiteSpace(cleanRequest.Email) || string.IsNullOrWhiteSpace(cleanRequest.Password))
            return;

        var centralUrl = ResolveCentralBillingServerUrl(null, allowDefaultFallback: true);
        if (string.IsNullOrWhiteSpace(centralUrl))
            return;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var content = System.Net.Http.Json.JsonContent.Create(cleanRequest);
            using var response = await RemotePlatformBillingHttpClient.PostAsync(
                $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/verify-login",
                content,
                timeoutCts.Token);
            if (response.IsSuccessStatusCode)
            {
                var res = await response.Content.ReadFromJsonAsync<CloudVerifyLoginResponseDto>(cancellationToken: timeoutCts.Token);
                var tok = res?.CloudSessionToken ?? res?.Account?.CloudSessionToken;
                if (!string.IsNullOrWhiteSpace(tok))
                {
                    GoogleCloudSyncService.SaveCachedCloudSessionToken(tok, CurrentWorkspaceId);
                    SetCachedCloudEmailVerified(res?.IsEmailVerified == true || res?.Account?.IsEmailVerified == true);
                }
            }
        }
        catch
        {
        }
    }

    public async Task RefreshCloudSessionVerificationStatusAsync(CancellationToken ct = default)
    {
        if (!IsAuthenticated || HasCustomServerUrl)
            return;

        LoadCachedCloudEmailVerifiedForCurrentWorkspace();

        var cloudToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
        if (string.IsNullOrWhiteSpace(cloudToken))
            return;

        var centralUrl = ResolveCentralBillingServerUrl(null, allowDefaultFallback: true);
        if (string.IsNullOrWhiteSpace(centralUrl))
            return;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/me-status");
            req.Headers.TryAddWithoutValidation("X-YouLink-Cloud-Token", cloudToken);
            using var resp = await RemotePlatformBillingHttpClient.SendAsync(req, timeoutCts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var me = await resp.Content.ReadFromJsonAsync<CloudSessionMeStatusDto>(cancellationToken: timeoutCts.Token);
                if (me is not null)
                {
                    var prev = NeedsCloudEmailVerification;
                    SetCachedCloudEmailVerified(me.IsEmailVerified);
                    if (prev != NeedsCloudEmailVerification)
                        AuthStateChanged?.Invoke();
                }
            }
        }
        catch
        {
        }
    }

    public async Task<string> SendConfirmMyEmailOtpAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var cloudToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
        if (string.IsNullOrWhiteSpace(cloudToken))
            throw new DomainException("Saia e entre novamente na sua conta para iniciar a confirmação de e-mail.");

        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/confirm-email/send")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new CloudConfirmMyEmailSendRequest(cloudToken))
        };
        req.Headers.TryAddWithoutValidation("X-YouLink-Cloud-Token", cloudToken);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await TryReadErrorMessageAsync(resp, ct)
                      ?? "Não foi possível enviar o código de verificação agora. Aguarde alguns segundos e tente novamente.";
            throw new DomainException(err);
        }

        var body = await resp.Content.ReadFromJsonAsync<SendEmailOtpResponse>(cancellationToken: ct);
        if (body is not null && body.ExpiresInSeconds == 0 && body.Sent)
        {
            SetCachedCloudEmailVerified(true);
            AuthStateChanged?.Invoke();
        }
        return body?.Message ?? "Enviamos um código de 6 dígitos para o seu e-mail.";
    }

    public async Task<string> VerifyConfirmMyEmailOtpAsync(string code, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var cleanCode = (code ?? string.Empty).Trim();
        if (cleanCode.Length != 6)
            throw new DomainException("Digite o código de 6 dígitos recebido no seu e-mail.");

        var cloudToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
        if (string.IsNullOrWhiteSpace(cloudToken))
            throw new DomainException("Saia e entre novamente na sua conta para confirmar seu e-mail.");

        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/confirm-email/verify")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new CloudConfirmMyEmailVerifyRequest(cleanCode, cloudToken))
        };
        req.Headers.TryAddWithoutValidation("X-YouLink-Cloud-Token", cloudToken);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await TryReadErrorMessageAsync(resp, ct) ?? "Código inválido ou expirado.";
            throw new DomainException(err);
        }

        var body = await resp.Content.ReadFromJsonAsync<CloudConfirmMyEmailResponse>(cancellationToken: ct);
        SetCachedCloudEmailVerified(true);
        AuthStateChanged?.Invoke();
        return body?.Message ?? "✓ E-mail confirmado com sucesso!";
    }

    public async Task<CloudClaimFreeTrialResponse> ClaimFreePremiumTrialAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var cloudToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
        if (string.IsNullOrWhiteSpace(cloudToken))
            throw new DomainException("Saia e entre novamente na sua conta para ativar os 7 dias grátis do Plano Premium.");

        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/claim-free-trial");
        req.Headers.TryAddWithoutValidation("X-YouLink-Cloud-Token", cloudToken);

        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadFromJsonAsync<CloudClaimFreeTrialResponse>(cancellationToken: ct);
        if (!resp.IsSuccessStatusCode || body is null || !body.Success)
        {
            throw new DomainException(body?.Message ?? "Não foi possível ativar o período de teste grátis nesta conta.");
        }

        await RefreshPlanFromCentralCloudBestEffortAsync(forceRefresh: true);
        return body;
    }

    public async Task<string> SendEmailChangeOtpAsync(string newEmail, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var cleanNewEmail = (newEmail ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanNewEmail) || !cleanNewEmail.Contains('@', StringComparison.Ordinal))
            throw new DomainException("Informe um novo endereço de e-mail válido.");

        var cloudToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
        if (string.IsNullOrWhiteSpace(cloudToken))
            throw new DomainException("Saia e entre novamente na sua conta antes de alterar o e-mail.");

        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/email-change/send")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new CloudEmailChangeSendOtpRequest(cleanNewEmail, cloudToken))
        };
        req.Headers.TryAddWithoutValidation("X-YouLink-Cloud-Token", cloudToken);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await TryReadErrorMessageAsync(resp, ct)
                      ?? "Não foi possível enviar o código para o novo e-mail.";
            throw new DomainException(err);
        }

        var body = await resp.Content.ReadFromJsonAsync<SendEmailOtpResponse>(cancellationToken: ct);
        return body?.Message ?? $"Enviamos um código de 6 dígitos para {cleanNewEmail}.";
    }

    private static async Task<string?> TryReadErrorMessageAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith('{'))
                return null;

            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == System.Text.Json.JsonValueKind.String)
                return err.GetString();
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == System.Text.Json.JsonValueKind.String)
                return msg.GetString();
        }
        catch
        {
        }
        return null;
    }

    public async Task<ForgotPasswordResponse> ForgotPasswordAsync(ForgotPasswordRequest request)
    {
        var identifier = (request.Email ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(identifier))
            throw new DomainException("Informe seu login ou e-mail cadastrado.");

        // Envia primeiro pelo mesmo serviço de e-mail da nuvem (Brevo/Resend/SMTP) usado na confirmação do WhatsApp.
        if (!HasCustomServerUrl)
        {
            var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
            if (string.IsNullOrWhiteSpace(centralUrl))
                centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
                using var resp = await client.PostAsJsonAsync(
                    $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/password-reset/send",
                    new CloudPasswordResetSendRequest(identifier));

                if (resp.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    var rawText = await resp.Content.ReadAsStringAsync();
                    if (!string.IsNullOrWhiteSpace(rawText) && rawText.TrimStart().StartsWith('{'))
                    {
                        var body = System.Text.Json.JsonSerializer.Deserialize<SendEmailOtpResponse>(
                            rawText,
                            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (body is not null)
                        {
                            if (!body.Sent)
                                throw new DomainException(body.Message);

                            return new ForgotPasswordResponse(body.Message);
                        }
                    }
                }
            }
            catch (DomainException)
            {
                throw;
            }
            catch
            {
                // Sem internet / servidor indisponível -> tenta fluxo local abaixo.
            }
        }

        await SwitchWorkspaceForIdentifierAsync(request.Email);
        return await ExecuteWithFallbackAsync(
            () => _apiClient.ForgotPasswordAsync(request),
            () => _authService.RequestPasswordResetAsync(request));
    }

    public async Task ResetPasswordAsync(ResetPasswordRequest request)
    {
        var identifier = (request.Email ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(identifier))
            throw new DomainException("Informe seu login ou e-mail cadastrado.");

        // Valida primeiro o código de 6 dígitos na nuvem (mesmo serviço Brevo/Resend/SMTP) e atualiza a senha lá e aqui.
        if (!HasCustomServerUrl)
        {
            var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
            if (string.IsNullOrWhiteSpace(centralUrl))
                centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
                using var resp = await client.PostAsJsonAsync(
                    $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/password-reset/confirm",
                    new CloudPasswordResetConfirmRequest(identifier, (request.ResetToken ?? string.Empty).Trim(), request.NewPassword));

                if (resp.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    var rawText = await resp.Content.ReadAsStringAsync();
                    if (!string.IsNullOrWhiteSpace(rawText) && rawText.TrimStart().StartsWith('{'))
                    {
                        var body = System.Text.Json.JsonSerializer.Deserialize<CloudPasswordResetConfirmResponse>(
                            rawText,
                            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (body is not null)
                        {
                            if (!body.Success)
                                throw new DomainException(body.Message);

                            // Atualiza também a senha no workspace local usando a própria nova senha digitada
                            // (o servidor não devolve mais NewPasswordHash por segurança anti pass-the-hash).
                            if (_workspaceRepository is not null && !string.IsNullOrWhiteSpace(request.NewPassword))
                            {
                                var targetLookup = !string.IsNullOrWhiteSpace(body.NormalizedEmail) ? body.NormalizedEmail : identifier;
                                var freshLocalHash = !string.IsNullOrWhiteSpace(body.NewPasswordHash)
                                    ? body.NewPasswordHash
                                    : new ClothingStore.Infrastructure.Security.Pbkdf2PasswordHasher().HashPassword(request.NewPassword);

                                await SwitchWorkspaceForIdentifierAsync(targetLookup);
                                var localUser = await _workspaceRepository.GetUserByEmailAsync(targetLookup)
                                                ?? await _workspaceRepository.GetUserByEmailAsync(identifier);
                                if (localUser is not null)
                                {
                                    var localEmp = await _workspaceRepository.GetEmployeeByUserIdAsync(localUser.Id);
                                    if (localEmp is not null)
                                    {
                                        localUser.SetPasswordHash(freshLocalHash);
                                        await _workspaceRepository.UpdateEmployeeAsync(localEmp, localUser);
                                    }
                                }
                            }
                            return;
                        }
                    }
                }
            }
            catch (DomainException)
            {
                throw;
            }
            catch
            {
                // Sem internet / servidor indisponível -> tenta fluxo local abaixo.
            }
        }

        await SwitchWorkspaceForIdentifierAsync(identifier);
        User? previousUser = _workspaceRepository is not null
            ? await _workspaceRepository.GetUserByEmailAsync(identifier)
            : null;
        var previousHash = previousUser?.PasswordHash;
        var previousEmail = previousUser?.Email;

        await ExecuteWithFallbackAsync(
            () => _apiClient.ResetPasswordAsync(request),
            () => _authService.ResetPasswordAsync(request));

        if (!HasCustomServerUrl && _workspaceRepository is not null)
        {
            var updatedUser = await _workspaceRepository.GetUserByEmailAsync(previousEmail ?? identifier);
            if (updatedUser is not null)
            {
                _ = SyncAccountByUserIdToCloudAsync(updatedUser.Id, previousEmail, previousHash);
            }
        }
    }

    public async Task ChangePasswordAsync(ChangePasswordRequest request)
    {
        EnsureAuthenticated();
        var userId = CurrentEmployee!.UserId;
        var previousUser = _workspaceRepository is not null
            ? await _workspaceRepository.GetUserByIdAsync(userId)
            : null;
        var previousHash = previousUser?.PasswordHash;
        var previousEmail = previousUser?.Email;

        await _authService.ChangePasswordAsync(userId, request);

        if (!HasCustomServerUrl && _workspaceRepository is not null)
        {
            _ = SyncAccountByUserIdToCloudAsync(userId, previousEmail, previousHash);
        }
    }

    public async Task<EmployeeProfileDto> UpdateUserProfileAsync(UpdateUserProfileRequest request)
    {
        EnsureAuthenticated();
        var userId = CurrentEmployee!.UserId;
        var previousUser = _workspaceRepository is not null
            ? await _workspaceRepository.GetUserByIdAsync(userId)
            : null;
        var previousHash = previousUser?.PasswordHash;
        var previousEmail = previousUser?.Email ?? CurrentEmployee.Email;
        var cleanNextEmail = (request.Email ?? string.Empty).Trim();
        var isEmailChanged = !string.IsNullOrWhiteSpace(previousEmail) &&
                             !string.Equals(cleanNextEmail, previousEmail.Trim(), StringComparison.OrdinalIgnoreCase);

        // Segurança crítica (Item 3): se o lojista estiver alterando o e-mail no modo nuvem,
        // valida o código OTP de 6 dígitos e confirma na nuvem ANTES de gravar localmente,
        // impedindo divergência silenciosa entre aparelho e servidor.
        if (isEmailChanged && !HasCustomServerUrl && _workspaceRepository is not null)
        {
            if (string.IsNullOrWhiteSpace(cleanNextEmail) || !cleanNextEmail.Contains('@', StringComparison.Ordinal))
                throw new DomainException("Informe um novo endereço de e-mail válido.");

            var cloudToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
            if (string.IsNullOrWhiteSpace(cloudToken))
                throw new DomainException("Saia e entre novamente na sua conta antes de alterar o e-mail.");

            if (string.IsNullOrWhiteSpace(request.EmailOtpCode) || request.EmailOtpCode.Trim().Length != 6)
            {
                var sentMsg = await SendEmailChangeOtpAsync(cleanNextEmail);
                throw new DomainException($"📧 {sentMsg} Digite o código de 6 dígitos no campo acima e clique novamente para confirmar a troca.");
            }

            if (string.IsNullOrWhiteSpace(previousHash))
                throw new DomainException("Credenciais locais indisponíveis para sincronizar a troca de e-mail.");

            var settings = await _workspaceRepository.GetStoreSettingsAsync();
            var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
            if (string.IsNullOrWhiteSpace(centralUrl))
                centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

            var syncDto = new CloudAccountCredentialSyncDto(
                FullName: string.IsNullOrWhiteSpace(request.FullName) ? CurrentEmployee.FullName : request.FullName.Trim(),
                Username: string.IsNullOrWhiteSpace(request.Username) ? CurrentEmployee.EffectiveUsername : request.Username.Trim(),
                Email: cleanNextEmail,
                PasswordHash: previousHash,
                Phone: request.Phone ?? CurrentEmployee.Phone,
                StoreName: !string.Equals(settings.StoreName?.Trim(), "Minha Loja", StringComparison.OrdinalIgnoreCase) ? settings.StoreName?.Trim() : null,
                StoreSlug: !string.Equals(settings.StoreSlug?.Trim(), "minha-loja", StringComparison.OrdinalIgnoreCase) ? settings.StoreSlug?.Trim() : null,
                PreviousEmail: previousEmail.Trim(),
                CloudSessionToken: cloudToken,
                EmailOtpCode: request.EmailOtpCode.Trim(),
                IsEmailVerified: true);

            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/upsert")
                {
                    Content = System.Net.Http.Json.JsonContent.Create(syncDto)
                };
                httpReq.Headers.TryAddWithoutValidation("X-YouLink-Cloud-Token", cloudToken);

                using var resp = await client.SendAsync(httpReq);
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await TryReadErrorMessageAsync(resp, CancellationToken.None)
                              ?? "Não foi possível confirmar o novo e-mail no servidor. Verifique o código informado.";
                    throw new DomainException(err);
                }

                var rawUpsert = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(rawUpsert);
                if (doc.RootElement.TryGetProperty("cloudSessionToken", out var tokProp) &&
                    tokProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(tokProp.GetString()))
                {
                    GoogleCloudSyncService.SaveCachedCloudSessionToken(tokProp.GetString(), CurrentWorkspaceId);
                }
                SetCachedCloudEmailVerified(true);
            }
            catch (DomainException)
            {
                throw;
            }
            catch
            {
                throw new DomainException(
                    "Sem conexão com o servidor YouLink no momento. A troca de e-mail exige confirmação online e não foi aplicada para evitar divergência na sua conta.");
            }
        }

        var updated = await _authService.UpdateUserProfileAsync(userId, request);
        if (_workspaceRepository is not null)
        {
            await _workspaceRepository.IndexAccountAsync(
                CurrentWorkspaceId,
                updated.Email,
                updated.EffectiveUsername);
        }

        CurrentEmployee = updated;
        _apiClient.SetSession(AccessToken ?? string.Empty, updated);

        if (HasSavedSessionFallback())
        {
            await PersistSessionAsync(
                new LoginResponse(AccessToken ?? string.Empty, DateTimeOffset.UtcNow.AddDays(30), updated),
                rememberMe: true,
                deferBackgroundCloudSync: isEmailChanged);
        }
        else
        {
            AuthStateChanged?.Invoke();
        }

        if (!isEmailChanged && !HasCustomServerUrl && _workspaceRepository is not null)
        {
            _ = SyncAccountByUserIdToCloudAsync(userId, previousEmail, previousHash);
        }

        return updated;
    }

    public async Task SetSecurityPinAsync(SetSecurityPinRequest request)
    {
        EnsureAuthenticated();
        await _authService.SetSecurityPinAsync(CurrentEmployee!.UserId, request);
        CurrentEmployee = CurrentEmployee with { HasSecurityPin = true };
        _apiClient.SetSession(AccessToken ?? string.Empty, CurrentEmployee);
        AuthStateChanged?.Invoke();
    }

    public async Task RemoveSecurityPinAsync(RemoveSecurityPinRequest request)
    {
        EnsureAuthenticated();
        await _authService.RemoveSecurityPinAsync(CurrentEmployee!.UserId, request);
        CurrentEmployee = CurrentEmployee with { HasSecurityPin = false };
        _apiClient.SetSession(AccessToken ?? string.Empty, CurrentEmployee);
        AuthStateChanged?.Invoke();
    }

    public Task<TwoFactorSetupDto> GenerateTwoFactorSetupAsync()
    {
        EnsureAuthenticated();
        return _authService.GenerateTwoFactorSetupAsync(CurrentEmployee!.UserId);
    }

    public async Task<EmployeeProfileDto> EnableTwoFactorAsync(EnableTwoFactorRequest request)
    {
        EnsureAuthenticated();
        var updated = await _authService.EnableTwoFactorAsync(CurrentEmployee!.UserId, request);
        CurrentEmployee = updated;
        _apiClient.SetSession(AccessToken ?? string.Empty, updated);
        AuthStateChanged?.Invoke();
        return updated;
    }

    public async Task<EmployeeProfileDto> DisableTwoFactorAsync(DisableTwoFactorRequest request)
    {
        EnsureAuthenticated();
        var updated = await _authService.DisableTwoFactorAsync(CurrentEmployee!.UserId, request);
        CurrentEmployee = updated;
        _apiClient.SetSession(AccessToken ?? string.Empty, updated);
        AuthStateChanged?.Invoke();
        return updated;
    }

    // Dashboard
    public Task<DashboardSummaryDto> GetDashboardSummaryAsync()
    {
        EnsureAuthenticated();
        return ExecuteWithFallbackAsync(
            () => _apiClient.GetDashboardSummaryAsync(),
            () => _stockService.GetDashboardSummaryAsync());
    }

    // Categorias & Produtos
    public Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync()
    {
        EnsureAuthenticated();
        return ExecuteWithFallbackAsync(
            () => _apiClient.GetCategoriesAsync(),
            () => _productService.GetAllCategoriesAsync());
    }

    public async Task<CategoryDto> CreateCategoryAsync(SaveCategoryRequest request)
    {
        EnsureProductPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.CreateCategoryAsync(request),
            () => _productService.CreateCategoryAsync(request));
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task<CategoryDto> UpdateCategoryAsync(Guid categoryId, SaveCategoryRequest request)
    {
        EnsureProductPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.UpdateCategoryAsync(categoryId, request),
            () => _productService.UpdateCategoryAsync(categoryId, request));
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public Task<IReadOnlyList<ProductDetailDto>> GetProductsAsync(
        string? search = null,
        Guid? categoryId = null,
        bool includeArchived = false)
    {
        EnsureAuthenticated();
        return ExecuteWithFallbackAsync(
            () => _apiClient.GetProductsAsync(search, categoryId, includeArchived),
            () => _productService.GetAdminProductsAsync(search, categoryId, includeArchived));
    }

    public Task<ProductDetailDto> GetProductByIdAsync(Guid productId)
    {
        EnsureAuthenticated();
        return ExecuteWithFallbackAsync(
            () => _apiClient.GetProductByIdAsync(productId),
            () => _productService.GetProductByIdAsync(productId));
    }

    public async Task<ProductDetailDto> CreateProductAsync(SaveProductRequest request)
    {
        EnsureProductPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.CreateProductAsync(request),
            () => _productService.CreateProductAsync(request, CurrentEmployee?.EmployeeId));
        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task<ProductDetailDto> UpdateProductAsync(Guid productId, SaveProductRequest request)
    {
        EnsureProductPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.UpdateProductAsync(productId, request),
            () => _productService.UpdateProductAsync(productId, request));
        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task<ProductDetailDto> ToggleProductVisibilityAsync(Guid productId, bool isVisibleOnSite)
    {
        EnsureProductPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.ToggleProductVisibilityAsync(productId, isVisibleOnSite),
            () => _productService.ToggleVisibilityAsync(productId, isVisibleOnSite));
        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task DeleteOrArchiveProductAsync(Guid productId)
    {
        EnsureProductPermission();
        await ExecuteWithFallbackAsync(
            () => _apiClient.DeleteOrArchiveProductAsync(productId),
            () => _productService.DeleteOrArchiveProductAsync(productId));
        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
    }

    public async Task<int> MergeDuplicateProductsByNameAsync()
    {
        EnsureProductPermission();
        var merged = await _productService.MergeDuplicateProductsByNameAsync(CurrentEmployee?.EmployeeId);
        if (merged > 0)
        {
            _cloudSyncService?.TriggerAutoSyncIfEnabled();
        }
        return merged;
    }

    // Imagens do Produto
    public async Task<ProductImageDto> AddProductImageByUrlAsync(Guid productId, AddProductImageByUrlRequest request)
    {
        EnsureProductPermission();
        ProductImageDto result;
        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            result = await _productService.AddProductImageByUrlAsync(productId, request);
        }
        else
        {
            result = await ExecuteWithFallbackAsync(
                () => _apiClient.AddProductImageByUrlAsync(productId, request),
                () => _productService.AddProductImageByUrlAsync(productId, request));
        }

        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task<ProductImageDto> UploadProductImageFileAsync(
        Guid productId,
        string fileName,
        Stream fileStream,
        string contentType,
        string? altText,
        bool isPrimary)
    {
        EnsureProductPermission();
        ProductImageDto result;
        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            if (fileStream.CanSeek)
                fileStream.Position = 0;
            result = await _productService.UploadProductImageAsync(productId, fileName, fileStream, contentType, altText, isPrimary);
        }
        else
        {
            result = await ExecuteWithFallbackAsync(
                () => _apiClient.UploadProductImageFileAsync(productId, fileName, fileStream, contentType, altText, isPrimary),
                () =>
                {
                    if (fileStream.CanSeek)
                        fileStream.Position = 0;
                    return _productService.UploadProductImageAsync(productId, fileName, fileStream, contentType, altText, isPrimary);
                });
        }

        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task SetPrimaryProductImageAsync(Guid productId, Guid imageId)
    {
        EnsureProductPermission();
        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            await _productService.SetPrimaryProductImageAsync(productId, imageId);
        }
        else
        {
            await ExecuteWithFallbackAsync(
                () => _apiClient.SetPrimaryProductImageAsync(productId, imageId),
                () => _productService.SetPrimaryProductImageAsync(productId, imageId));
        }

        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
    }

    public async Task DeleteProductImageAsync(Guid productId, Guid imageId)
    {
        EnsureProductPermission();
        if (_workspaceRepository is not null && !HasCustomServerUrl)
        {
            await _productService.DeleteProductImageAsync(productId, imageId);
        }
        else
        {
            await ExecuteWithFallbackAsync(
                () => _apiClient.DeleteProductImageAsync(productId, imageId),
                () => _productService.DeleteProductImageAsync(productId, imageId));
        }

        NotifyStoreDataMutated();
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
    }

    // Variantes
    public async Task<ProductVariantDto> AddVariantAsync(Guid productId, SaveProductVariantRequest request)
    {
        EnsureProductPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.AddVariantAsync(productId, request),
            () => _productService.AddVariantAsync(productId, CurrentEmployee!.EmployeeId, request));
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task<ProductVariantDto> UpdateVariantAsync(Guid variantId, SaveProductVariantRequest request)
    {
        EnsureProductPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.UpdateVariantAsync(variantId, request),
            () => _productService.UpdateVariantAsync(variantId, request, CurrentEmployee?.EmployeeId));
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public async Task DeleteVariantAsync(Guid variantId)
    {
        EnsureProductPermission();
        await ExecuteWithFallbackAsync(
            () => _apiClient.DeleteVariantAsync(variantId),
            () => _productService.DeleteVariantAsync(variantId));
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
    }

    // Controle de Estoque e Movimentações
    public async Task<StockMovementDto> RegisterStockMovementAsync(CreateStockMovementRequest request)
    {
        EnsureStockPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.RegisterStockMovementAsync(request),
            () => _stockService.RegisterMovementAsync(CurrentEmployee!.EmployeeId, request));
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public Task<IReadOnlyList<StockMovementDto>> GetStockMovementsAsync(
        Guid? productId = null,
        Guid? variantId = null,
        int limit = 100)
    {
        EnsureAuthenticated();
        return ExecuteWithFallbackAsync(
            () => _apiClient.GetStockMovementsAsync(productId, variantId, limit),
            () => _stockService.GetMovementsAsync(productId, variantId, null, limit));
    }

    // Funcionários (AdminOnly)
    public Task<IReadOnlyList<EmployeeProfileDto>> GetEmployeesAsync()
    {
        EnsureAdminPermission();
        return ExecuteWithFallbackAsync(
            () => _apiClient.GetEmployeesAsync(),
            () => _employeeAndSettingsService.GetEmployeesAsync());
    }

    public async Task<EmployeeProfileDto> CreateEmployeeAsync(CreateEmployeeRequest request)
    {
        EnsureAdminPermission();

        if (ShouldTryRemoteApi)
        {
            try
            {
                var remote = await _apiClient.CreateEmployeeAsync(request);
                LastAccountActionWasLocalOnly = false;
                return remote;
            }
            catch (Exception ex) when (IsConnectionOrTimeoutError(ex))
            {
                _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
            }
            catch (InvalidOperationException ex) when (HasCustomServerUrl || IsEndpointUnavailableOnHubError(ex))
            {
                // Sessão iniciada offline no celular antes de conectar o Servidor Central:
                // cria localmente e sincroniza a conta para o Receptor LAN / YouLink Admin.
            }
        }

        var local = await _employeeAndSettingsService.CreateEmployeeAsync(request);
        LastAccountActionWasLocalOnly = true;
        SetPendingAccountSync(true);
        var synced = await TrySyncLocalAccountsQuietlyAsync();
        if (synced is not null && synced.ImportedCount > 0)
        {
            LastAccountActionWasLocalOnly = false;
        }
        return local;
    }

    public Task<EmployeeProfileDto> UpdateEmployeeAsync(Guid employeeId, UpdateEmployeeRequest request)
    {
        EnsureAdminPermission();
        return ExecuteWithFallbackAsync(
            () => _apiClient.UpdateEmployeeAsync(employeeId, request),
            () => _employeeAndSettingsService.UpdateEmployeeAsync(employeeId, request));
    }

    public Task<EmployeeProfileDto> SetEmployeeActiveStatusAsync(Guid employeeId, bool isActive)
    {
        EnsureAdminPermission();
        return ExecuteWithFallbackAsync(
            () => _apiClient.SetEmployeeActiveStatusAsync(employeeId, isActive),
            () => _employeeAndSettingsService.SetEmployeeActiveStatusAsync(employeeId, isActive));
    }

    // Configurações da Loja (AdminOnly)
    public Task<AdminStoreSettingsDto> GetStoreSettingsAsync()
    {
        EnsureAdminPermission();
        return ExecuteWithFallbackAsync(
            () => _apiClient.GetStoreSettingsAsync(),
            () => _employeeAndSettingsService.GetAdminStoreSettingsAsync());
    }

    public string GetPublicPortalBaseUrl()
    {
        var candidate = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestPlatformCatalog?.CentralCatalogServerUrl);
        if (!string.IsNullOrWhiteSpace(candidate))
            return candidate;

        candidate = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (!string.IsNullOrWhiteSpace(candidate))
            return candidate;

        candidate = WhatsAppLinkBuilder.NormalizePublicServerUrl(CurrentServerUrl);
        if (!string.IsNullOrWhiteSpace(candidate) &&
            !candidate.Contains("localhost", StringComparison.OrdinalIgnoreCase) &&
            !candidate.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            return candidate;
        }

        return AppUpdateCatalog.DefaultCentralPlatformServerUrl.TrimEnd('/');
    }

    public string? GetSupportWhatsappUrl(string? message = null) =>
        WhatsAppLinkBuilder.BuildSupportWhatsappUrl(LatestPlatformCatalog?.SupportWhatsappNumber, message);

    public async Task OpenExternalUrlSafeAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            await Launcher.Default.OpenAsync(new Uri(url));
        }
        catch
        {
        }
    }

    public async Task<PlatformPlanCatalogDto?> TryLoadPublicPlatformCatalogAsync(CancellationToken ct = default)
    {
        if (LatestPlatformCatalog is not null)
            return LatestPlatformCatalog;

        if (ShouldTryRemoteApi && !string.IsNullOrWhiteSpace(CurrentServerUrl))
        {
            try
            {
                var catalog = await _apiClient.GetPlatformPlanCatalogAsync(ct);
                LatestPlatformCatalog = catalog;
                return catalog;
            }
            catch
            {
            }
        }

        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        try
        {
            var centralCatalog = await CreateCentralBillingClient(centralUrl).GetPlatformPlanCatalogAsync(ct);
            LatestPlatformCatalog = centralCatalog;
            return centralCatalog;
        }
        catch
        {
            return LatestPlatformCatalog;
        }
    }

    public async Task<SendEmailOtpResponse> SendEmailVerificationCodeAsync(
        string email,
        string purpose = "store_verification",
        string? contextLabel = null,
        CancellationToken ct = default)
    {
        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
            using var resp = await client.PostAsJsonAsync(
                $"{centralUrl.TrimEnd('/')}/api/cloud/email-otp/send",
                new SendEmailOtpRequest(email, purpose, contextLabel),
                ct);

            var rawText = await resp.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(rawText) && rawText.TrimStart().StartsWith('{'))
            {
                try
                {
                    var body = System.Text.Json.JsonSerializer.Deserialize<SendEmailOtpResponse>(
                        rawText,
                        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (body is not null)
                        return body;
                }
                catch
                {
                }
            }

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new SendEmailOtpResponse(
                    Sent: false,
                    ProviderConfigured: false,
                    MaskedEmail: string.Empty,
                    ExpiresInSeconds: 0,
                    ResendAfterSeconds: 0,
                    Message: "O servidor na nuvem (Render) ainda está na versão anterior e precisa ser reimplantado (Manual Deploy) com um provedor de e-mail (Resend, Brevo ou SMTP) para enviar o código.");
            }

            return new SendEmailOtpResponse(
                Sent: false,
                ProviderConfigured: false,
                MaskedEmail: string.Empty,
                ExpiresInSeconds: 0,
                ResendAfterSeconds: 0,
                Message: $"O servidor retornou HTTP {(int)resp.StatusCode} ao enviar o código por e-mail.");
        }
        catch (Exception ex)
        {
            return new SendEmailOtpResponse(
                Sent: false,
                ProviderConfigured: false,
                MaskedEmail: string.Empty,
                ExpiresInSeconds: 0,
                ResendAfterSeconds: 0,
                Message: $"Não foi possível conectar ao servidor para enviar o e-mail: {ex.Message}");
        }
    }

    public async Task<VerifyEmailOtpResponse> VerifyEmailVerificationCodeAsync(
        string email,
        string code,
        string purpose = "store_verification",
        CancellationToken ct = default)
    {
        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
            using var resp = await client.PostAsJsonAsync(
                $"{centralUrl.TrimEnd('/')}/api/cloud/email-otp/verify",
                new VerifyEmailOtpRequest(email, code, purpose),
                ct);

            var rawText = await resp.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(rawText) && rawText.TrimStart().StartsWith('{'))
            {
                try
                {
                    var body = System.Text.Json.JsonSerializer.Deserialize<VerifyEmailOtpResponse>(
                        rawText,
                        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (body is not null)
                        return body;
                }
                catch
                {
                }
            }

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new VerifyEmailOtpResponse(
                    Verified: false,
                    NormalizedEmail: string.Empty,
                    Message: "O servidor na nuvem (Render) ainda precisa ser reimplantado para validar códigos por e-mail.");
            }

            return new VerifyEmailOtpResponse(
                Verified: false,
                NormalizedEmail: string.Empty,
                Message: $"O servidor retornou HTTP {(int)resp.StatusCode} ao validar o código.");
        }
        catch (Exception ex)
        {
            return new VerifyEmailOtpResponse(
                Verified: false,
                NormalizedEmail: string.Empty,
                Message: $"Não foi possível validar o código agora: {ex.Message}");
        }
    }

    /// <summary>
    /// Retorna configurações da loja incluindo a chave Pix/preços dos planos para qualquer usuário autenticado,
    /// sem sobrescrever com placeholder quando não for administrador.
    /// </summary>
    public async Task<AdminStoreSettingsDto> GetPlanCatalogSettingsAsync()
    {
        EnsureAuthenticated();
        var syncedSettings = await RefreshPlanFromCentralCloudBestEffortAsync();
        var settings = syncedSettings ?? (IsAdmin
            ? await GetStoreSettingsAsync()
            : await _employeeAndSettingsService.GetAdminStoreSettingsAsync());

        if (ShouldTryRemoteApi)
        {
            try
            {
                var catalog = await _apiClient.GetPlatformPlanCatalogAsync();
                LatestPlatformCatalog = catalog;
                await ApplyCatalogCentralServerUrlAsync(catalog.CentralCatalogServerUrl);
                return settings with
                {
                    BasicPlanMonthlyPrice = catalog.BasicPlanMonthlyPrice > 0m ? catalog.BasicPlanMonthlyPrice : settings.BasicPlanMonthlyPrice,
                    IntermediaryPlanMonthlyPrice = catalog.IntermediaryPlanMonthlyPrice > 0m ? catalog.IntermediaryPlanMonthlyPrice : settings.IntermediaryPlanMonthlyPrice,
                    PremiumPlanMonthlyPrice = catalog.PremiumPlanMonthlyPrice > 0m ? catalog.PremiumPlanMonthlyPrice : settings.PremiumPlanMonthlyPrice
                };
            }
            catch (Exception ex) when (IsConnectionOrTimeoutError(ex))
            {
                _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
            }
            catch (InvalidOperationException)
            {
                // Mantém os preços locais se o servidor conectado ainda não expõe /api/platform-sync/plan-catalog.
            }
        }

        var centralUrl = ResolveCentralBillingServerUrl(settings, allowDefaultFallback: false);
        if (!string.IsNullOrWhiteSpace(centralUrl) &&
            !string.Equals(centralUrl, _apiClient.CurrentBaseAddress, StringComparison.OrdinalIgnoreCase) &&
            LatestPlatformCatalog?.HasPlatformMercadoPagoConnected != true)
        {
            try
            {
                var centralCatalog = await CreateCentralBillingClient(centralUrl).GetPlatformPlanCatalogAsync();
                LatestPlatformCatalog = centralCatalog;
                return settings with
                {
                    BasicPlanMonthlyPrice = centralCatalog.BasicPlanMonthlyPrice > 0m ? centralCatalog.BasicPlanMonthlyPrice : settings.BasicPlanMonthlyPrice,
                    IntermediaryPlanMonthlyPrice = centralCatalog.IntermediaryPlanMonthlyPrice > 0m ? centralCatalog.IntermediaryPlanMonthlyPrice : settings.IntermediaryPlanMonthlyPrice,
                    PremiumPlanMonthlyPrice = centralCatalog.PremiumPlanMonthlyPrice > 0m ? centralCatalog.PremiumPlanMonthlyPrice : settings.PremiumPlanMonthlyPrice
                };
            }
            catch
            {
            }
        }

        return settings;
    }

    public async Task<AdminStoreSettingsDto> UpdateStoreSettingsAsync(
        UpdateStoreSettingsRequest request,
        bool suppressAutoSync = false)
    {
        EnsureAdminPermission();
        var result = await ExecuteWithFallbackAsync(
            () => _apiClient.UpdateStoreSettingsAsync(request),
            () => _employeeAndSettingsService.UpdateStoreSettingsAsync(CurrentEmployee!.EmployeeId, request));
        if (_workspaceRepository is not null && CurrentEmployee is not null)
        {
            SetPendingCloudAccountSync(true);
            _ = SyncAccountByUserIdToCloudAsync(CurrentEmployee.UserId);
        }
        if (!suppressAutoSync)
        {
            _cloudSyncService?.TriggerAutoSyncIfEnabled();
        }
        return result;
    }

    public async Task<AdminStoreSettingsDto> ActivateSiteAsync(bool suppressAutoSync = false)
    {
        EnsureAdminPermission();
        var result = await _employeeAndSettingsService.ActivateStoreSiteAsync(CurrentEmployee?.EmployeeId);
        if (!suppressAutoSync)
        {
            _cloudSyncService?.TriggerAutoSyncIfEnabled();
        }
        return result;
    }

    public async Task<AdminStoreSettingsDto> DeactivateSiteAsync(string reason)
    {
        EnsureAdminPermission();
        var result = await _employeeAndSettingsService.DeactivateStoreSiteAsync(CurrentEmployee?.EmployeeId, reason);
        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return result;
    }

    public Task<AdminStoreSettingsDto> UploadStoreLogoAsync(string fileName, Stream fileStream, string contentType)
    {
        EnsureAdminPermission();
        return ExecuteWithFallbackAsync(
            () => _apiClient.UploadStoreLogoAsync(fileName, fileStream, contentType),
            () =>
            {
                if (fileStream.CanSeek)
                    fileStream.Position = 0;
                return _employeeAndSettingsService.UploadStoreLogoAsync(CurrentEmployee!.EmployeeId, fileName, fileStream, contentType);
            });
    }

    public Task<AdminStoreSettingsDto> RemoveStoreLogoAsync()
    {
        EnsureAdminPermission();
        return ExecuteWithFallbackAsync(
            () => _apiClient.RemoveStoreLogoAsync(),
            () => _employeeAndSettingsService.RemoveStoreLogoAsync(CurrentEmployee!.EmployeeId));
    }

    public async Task<PlatformGiftCardValidationResponse> ValidateActivationCodeAsync(string code)
    {
        EnsureAdminPermission();

        if (string.IsNullOrWhiteSpace(code))
            throw new DomainException("Digite o código do Gift Card para validar.");

        var localSettings = await _employeeAndSettingsService.GetAdminStoreSettingsAsync();
        var storeName = string.IsNullOrWhiteSpace(localSettings.StoreName)
            ? CurrentEmployee?.FullName ?? "Loja Cliente"
            : localSettings.StoreName.Trim();
        var req = new PlatformGiftCardRedeemRequest(
            Code: code.Trim().ToUpperInvariant().Replace(" ", "-"),
            StoreName: storeName,
            EmployeeId: CurrentEmployee?.EmployeeId);

        if (HasCustomServerUrl || ShouldTryRemoteApi)
        {
            try
            {
                return await _apiClient.ValidatePlatformGiftCardAsync(req);
            }
            catch
            {
            }
        }

        var centralUrl = ResolveCentralBillingServerUrl(localSettings);
        if (!string.IsNullOrWhiteSpace(centralUrl) &&
            !string.Equals(centralUrl.TrimEnd('/'), (_apiClient.CurrentBaseAddress ?? string.Empty).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var centralClient = CreateCentralBillingClient(centralUrl);
                return await centralClient.ValidatePlatformGiftCardAsync(req);
            }
            catch
            {
            }
        }

        return await _employeeAndSettingsService.ValidateGiftCardForRemoteStoreAsync(req);
    }

    public async Task<RedeemActivationCodeResponse> RedeemActivationCodeAsync(RedeemActivationCodeRequest request)
    {
        EnsureAdminPermission();

        var localSettings = await _employeeAndSettingsService.GetAdminStoreSettingsAsync();
        var redeemingStoreName = string.IsNullOrWhiteSpace(localSettings.StoreName)
            ? CurrentEmployee?.FullName ?? "Loja Cliente"
            : localSettings.StoreName.Trim();

        var remoteRedeemRequest = new PlatformGiftCardRedeemRequest(
            Code: request.Code,
            StoreName: redeemingStoreName,
            EmployeeId: CurrentEmployee?.EmployeeId);

        RedeemActivationCodeResponse? response = null;
        var triedConfiguredApiClient = false;
        var anyRemoteEndpointConfirmedNotFound = false;
        var remoteUnavailableReasons = new List<string>();

        if (HasCustomServerUrl || ShouldTryRemoteApi)
        {
            triedConfiguredApiClient = true;
            var outcome = await TryRedeemGiftCardDetailedAsync(
                _apiClient,
                remoteRedeemRequest,
                updateSkipTimerOnTimeout: true);
            response = outcome.Response;
            if (outcome.ConfirmedNotFound)
                anyRemoteEndpointConfirmedNotFound = true;
            else if (response is null && !string.IsNullOrWhiteSpace(outcome.UnavailableReason))
                remoteUnavailableReasons.Add(outcome.UnavailableReason);
        }

        if (response is null)
        {
            try
            {
                response = await _employeeAndSettingsService.RedeemActivationCodeAsync(request, CurrentEmployee?.EmployeeId);
                _ = NotifyRemoteGiftCardRedeemedQuietlyAsync(remoteRedeemRequest, localSettings);
            }
            catch (DomainException localNotFoundEx) when (IsGiftCardNotFoundError(localNotFoundEx))
            {
                if (!triedConfiguredApiClient && !string.IsNullOrWhiteSpace(_apiClient.CurrentBaseAddress))
                {
                    var outcome = await TryRedeemGiftCardDetailedAsync(
                        _apiClient,
                        remoteRedeemRequest,
                        updateSkipTimerOnTimeout: false);
                    response = outcome.Response;
                    if (outcome.ConfirmedNotFound)
                        anyRemoteEndpointConfirmedNotFound = true;
                    else if (response is null && !string.IsNullOrWhiteSpace(outcome.UnavailableReason))
                        remoteUnavailableReasons.Add(outcome.UnavailableReason);
                }

                if (response is null)
                {
                    var centralUrl = ResolveCentralBillingServerUrl(localSettings);
                    if (!string.IsNullOrWhiteSpace(centralUrl) &&
                        !string.Equals(centralUrl.TrimEnd('/'), (_apiClient.CurrentBaseAddress ?? string.Empty).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    {
                        var centralClient = CreateCentralBillingClient(centralUrl);
                        var outcome = await TryRedeemGiftCardDetailedAsync(
                            centralClient,
                            remoteRedeemRequest,
                            updateSkipTimerOnTimeout: false);
                        response = outcome.Response;
                        if (outcome.ConfirmedNotFound)
                            anyRemoteEndpointConfirmedNotFound = true;
                        else if (response is null && !string.IsNullOrWhiteSpace(outcome.UnavailableReason))
                            remoteUnavailableReasons.Add(outcome.UnavailableReason);
                    }
                }

                if (response is null)
                {
                    if (!anyRemoteEndpointConfirmedNotFound && remoteUnavailableReasons.Count > 0)
                    {
                        throw new DomainException(
                            $"Não foi possível validar o Gift Card '{remoteRedeemRequest.Code.Trim().ToUpperInvariant()}' no servidor central ({string.Join("; ", remoteUnavailableReasons)}). Verifique sua conexão ou se o Gift Card já foi sincronizado no Painel Admin.");
                    }

                    throw;
                }
            }
        }

        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        RaisePlanPopupFromSettings(response.UpdatedSettings, "redeem", forcePopup: true);
        PlanEntitlementActivated?.Invoke(response.UpdatedSettings);
        AuthStateChanged?.Invoke();
        return response;
    }

    private sealed record RemoteGiftCardRedeemOutcome(
        RedeemActivationCodeResponse? Response,
        bool ConfirmedNotFound,
        string? UnavailableReason);

    private Task<RedeemActivationCodeResponse?> TryRedeemGiftCardViaClientAsync(
        AdminApiClient client,
        PlatformGiftCardRedeemRequest remoteRedeemRequest,
        bool updateSkipTimerOnTimeout) =>
        TryRedeemGiftCardDetailedAsync(client, remoteRedeemRequest, updateSkipTimerOnTimeout)
            .ContinueWith(t => t.Result.Response, TaskContinuationOptions.OnlyOnRanToCompletion);

    private async Task<RemoteGiftCardRedeemOutcome> TryRedeemGiftCardDetailedAsync(
        AdminApiClient client,
        PlatformGiftCardRedeemRequest remoteRedeemRequest,
        bool updateSkipTimerOnTimeout)
    {
        var serverLabel = string.IsNullOrWhiteSpace(client.CurrentBaseAddress)
            ? "servidor"
            : client.CurrentBaseAddress.TrimEnd('/');
        try
        {
            var remoteGrant = await client.RedeemPlatformGiftCardAsync(remoteRedeemRequest);
            var applied = await _employeeAndSettingsService.ApplyRedeemedRemoteGiftCardAsync(
                remoteGrant,
                CurrentEmployee?.EmployeeId);
            return new RemoteGiftCardRedeemOutcome(applied, ConfirmedNotFound: false, UnavailableReason: null);
        }
        catch (Exception ex) when (IsConnectionOrTimeoutError(ex))
        {
            if (updateSkipTimerOnTimeout)
            {
                _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
            }
            return new RemoteGiftCardRedeemOutcome(null, ConfirmedNotFound: false, UnavailableReason: $"{serverLabel}: sem conexão ou tempo esgotado");
        }
        catch (InvalidOperationException ex) when (IsEndpointUnavailableOnHubError(ex))
        {
            return new RemoteGiftCardRedeemOutcome(null, ConfirmedNotFound: false, UnavailableReason: $"{serverLabel}: endpoint de Gift Card indisponível");
        }
        catch (InvalidOperationException ex) when (IsGiftCardNotFoundError(ex))
        {
            return new RemoteGiftCardRedeemOutcome(null, ConfirmedNotFound: true, UnavailableReason: null);
        }
        catch (DomainException ex) when (IsGiftCardNotFoundError(ex))
        {
            return new RemoteGiftCardRedeemOutcome(null, ConfirmedNotFound: true, UnavailableReason: null);
        }
        catch (InvalidOperationException ex)
        {
            throw new DomainException(ex.Message);
        }
    }

    private async Task NotifyRemoteGiftCardRedeemedQuietlyAsync(
        PlatformGiftCardRedeemRequest remoteRedeemRequest,
        AdminStoreSettingsDto localSettings)
    {
        try
        {
            var centralUrl = ResolveCentralBillingServerUrl(localSettings);
            if (!string.IsNullOrWhiteSpace(centralUrl))
            {
                var centralClient = CreateCentralBillingClient(centralUrl);
                await centralClient.RedeemPlatformGiftCardAsync(remoteRedeemRequest);
            }
        }
        catch
        {
        }
    }

    private static bool IsGiftCardNotFoundError(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;
        return msg.Contains("não encontrado", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("nao encontrado", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("not found", StringComparison.OrdinalIgnoreCase);
    }

    public Task<CheckDomainAvailabilityResponse> CheckDomainAvailabilityAsync(string domain, CancellationToken ct = default)
    {
        if (_cloudSyncService is not null)
        {
            return _cloudSyncService.CheckDomainAvailabilityAsync(domain, ct);
        }

        return ExecuteWithFallbackAsync(
            () => _apiClient.CheckDomainAvailabilityAsync(domain, ct),
            () => Task.FromResult(new CheckDomainAvailabilityResponse(
                domain,
                true,
                "Available",
                $"Domínio '{domain}' verificado para publicação no Google Cloud.",
                $"https://{domain.Trim().TrimEnd('/')}",
                [])));
    }

    /// <summary>
    /// Verifica diretamente no servidor central (Render) se o servidor está online e se o endereço
    /// <c>/loja/{slug}</c> está livre (ou já pertence à conta logada), sugerindo alternativas livres em caso de conflito.
    /// </summary>
    public async Task<RenderStoreLinkAvailabilityDto> CheckRenderStoreLinkAvailabilityAsync(
        string? slugOrStoreName,
        CancellationToken ct = default)
    {
        var normalizedSlug = WhatsAppLinkBuilder.GenerateStoreSlug(slugOrStoreName);
        var renderBaseUrl = GetPublicPortalBaseUrl().TrimEnd('/');
        var fullUrl = WhatsAppLinkBuilder.BuildStoreCatalogUrl(renderBaseUrl, normalizedSlug);
        var email = CurrentEmployee?.Email;
        var username = CurrentEmployee?.EffectiveUsername;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(18));

        try
        {
            var client = new AdminApiClient(RemotePlatformBillingHttpClient);
            client.UpdateBaseAddress(renderBaseUrl);
            return await client.CheckRenderStoreLinkAvailabilityAsync(normalizedSlug, email, username, timeoutCts.Token);
        }
        catch (Exception ex) when (AdminApiClient.IsEndpointUnavailableError(ex))
        {
            // Fallback compatível enquanto o Render ainda finaliza o deploy do novo endpoint:
            // testa /health e /api/public/stores/{slug}/settings diretamente no Render.
            try
            {
                using var healthResp = await RemotePlatformBillingHttpClient.GetAsync($"{renderBaseUrl}/health", timeoutCts.Token);
                if (!healthResp.IsSuccessStatusCode)
                {
                    return new RenderStoreLinkAvailabilityDto(
                        normalizedSlug,
                        fullUrl,
                        ServerOnline: false,
                        IsAvailable: false,
                        OwnedByCurrentAccount: false,
                        Message: $"Servidor Render respondeu HTTP {(int)healthResp.StatusCode}. Tente novamente em alguns segundos.",
                        Suggestions: []);
                }

                using var storeResp = await RemotePlatformBillingHttpClient.GetAsync(
                    $"{renderBaseUrl}/api/public/stores/{Uri.EscapeDataString(normalizedSlug)}/settings",
                    timeoutCts.Token);

                if (storeResp.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return new RenderStoreLinkAvailabilityDto(
                        normalizedSlug,
                        fullUrl,
                        ServerOnline: true,
                        IsAvailable: true,
                        OwnedByCurrentAccount: false,
                        Message: "Endereço disponível no servidor Render!",
                        Suggestions: []);
                }

                if (storeResp.IsSuccessStatusCode)
                {
                    if (IsAuthenticated)
                    {
                        var currentStore = await _employeeAndSettingsService.GetAdminStoreSettingsAsync();
                        if (!string.IsNullOrWhiteSpace(currentStore.StoreSlug) &&
                            !string.Equals(currentStore.StoreSlug, "minha-loja", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(WhatsAppLinkBuilder.GenerateStoreSlug(currentStore.StoreSlug), normalizedSlug, StringComparison.OrdinalIgnoreCase))
                        {
                            return new RenderStoreLinkAvailabilityDto(
                                normalizedSlug,
                                fullUrl,
                                ServerOnline: true,
                                IsAvailable: true,
                                OwnedByCurrentAccount: true,
                                Message: "Este endereço no servidor Render já pertence à sua loja!",
                                Suggestions: []);
                        }
                    }

                    return new RenderStoreLinkAvailabilityDto(
                        normalizedSlug,
                        fullUrl,
                        ServerOnline: true,
                        IsAvailable: false,
                        OwnedByCurrentAccount: false,
                        Message: "Este endereço já está em uso por outra loja no servidor Render.",
                        Suggestions: [$"{normalizedSlug}-oficial", $"{normalizedSlug}-loja", $"{normalizedSlug}-2"]);
                }
            }
            catch
            {
            }

            return new RenderStoreLinkAvailabilityDto(
                normalizedSlug,
                fullUrl,
                ServerOnline: false,
                IsAvailable: false,
                OwnedByCurrentAccount: false,
                Message: "Servidor Render indisponível ou acordando no momento. Tente novamente em alguns segundos.",
                Suggestions: []);
        }
        catch
        {
            return new RenderStoreLinkAvailabilityDto(
                normalizedSlug,
                fullUrl,
                ServerOnline: false,
                IsAvailable: false,
                OwnedByCurrentAccount: false,
                Message: "Servidor Render indisponível ou acordando no momento. Tente novamente em alguns segundos.",
                Suggestions: []);
        }
    }

    public Task<FreeDomainSearchResponse> SearchFreeDomainsAsync(string? storeNameOrKeyword, CancellationToken ct = default)
    {
        if (_cloudSyncService is not null)
            return _cloudSyncService.SearchFreeDomainsAsync(storeNameOrKeyword, ct: ct);

        return FreeDomainFinder.SearchAvailableFreeDomainsAsync(storeNameOrKeyword, FallbackDnsHttpClient, ct: ct);
    }

    public Task<(bool Success, string Message)> UpdateDuckDnsAsync(string domainOrSubdomain, string token, string? ipv4 = null, CancellationToken ct = default)
    {
        if (_cloudSyncService is not null)
            return _cloudSyncService.UpdateDuckDnsAsync(domainOrSubdomain, token, ipv4, ct);

        return FreeDomainFinder.UpdateDuckDnsIpAsync(domainOrSubdomain, token, ipv4, FallbackDnsHttpClient, ct);
    }

    public Task<OwnServerHealthCheckResult> TestOwnServerConnectionAsync(
        string? targetUrl,
        CancellationToken ct = default,
        IProgress<string>? progress = null)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is not null)
            return _cloudSyncService.TestOwnServerConnectionAsync(targetUrl, ct, progress);

        return Task.FromResult(new OwnServerHealthCheckResult(
            false,
            targetUrl ?? string.Empty,
            null,
            0,
            "Serviço de nuvem indisponível para teste neste ambiente."));
    }

    public Task<GoogleAccountTierVerificationResult> VerifyGoogleAccountByTokenAsync(
        string accessToken,
        string? googleOAuthClientId = null,
        CancellationToken ct = default)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is not null)
            return _cloudSyncService.VerifyGoogleAccountByTokenAsync(accessToken, googleOAuthClientId, ct);

        return _employeeAndSettingsService.VerifyAndSaveGoogleAccountAsync(
            CurrentEmployee?.EmployeeId,
            accessToken,
            googleOAuthClientId,
            FallbackDnsHttpClient,
            ct);
    }

    public Task<GoogleAccountTierVerificationResult> VerifyGoogleAccountViaBrowserOAuthAsync(
        string googleOAuthClientId,
        CancellationToken ct = default)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is not null)
            return _cloudSyncService.VerifyGoogleAccountViaBrowserOAuthAsync(googleOAuthClientId, ct);

        return Task.FromResult(new GoogleAccountTierVerificationResult(
            false, null, null, null, null, null,
            GoogleAccountTierVerifier.TierNone, false, false, "Indisponível",
            "Login via navegador Google só está disponível no app Windows/Mobile. Cole o Access Token Google manualmente.",
            null));
    }

    public async Task<AdminStoreSettingsDto> ClearGoogleAccountVerificationAsync(CancellationToken ct = default)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is not null)
            return await _cloudSyncService.ClearGoogleAccountVerificationAsync(ct);

        return await _employeeAndSettingsService.ClearGoogleAccountVerificationAsync(CurrentEmployee?.EmployeeId, ct);
    }

    public async Task<string?> TrySyncCentralCatalogUrlFromAdminAsync(
        bool force = false,
        CancellationToken ct = default)
    {
        if (!force && DateTimeOffset.UtcNow - _lastCentralCatalogCheckAt < TimeSpan.FromSeconds(45))
            return LatestAdminCentralServerUrl ?? GoogleCloudSyncService.GetCachedCentralCatalogUrl(CurrentWorkspaceId);

        _lastCentralCatalogCheckAt = DateTimeOffset.UtcNow;

        if (!ShouldTryRemoteApi)
            return GoogleCloudSyncService.GetCachedCentralCatalogUrl(CurrentWorkspaceId);

        try
        {
            var catalog = await _apiClient.GetPlatformPlanCatalogAsync(ct);
            await ApplyCatalogCentralServerUrlAsync(catalog.CentralCatalogServerUrl, ct);
            return LatestAdminCentralServerUrl ?? GoogleCloudSyncService.GetCachedCentralCatalogUrl(CurrentWorkspaceId);
        }
        catch
        {
            return LatestAdminCentralServerUrl ?? GoogleCloudSyncService.GetCachedCentralCatalogUrl(CurrentWorkspaceId);
        }
    }

    private async Task ApplyCatalogCentralServerUrlAsync(string? url, CancellationToken ct = default)
    {
        var normalized = GoogleCloudSyncService.NormalizePublicServerUrl(url);
        if (string.IsNullOrWhiteSpace(normalized))
            return;

        LatestAdminCentralServerUrl = normalized;
        if (_cloudSyncService is not null)
        {
            await _cloudSyncService.SyncCentralServerUrlFromCatalogAsync(normalized, ct);
        }
    }

    public async Task<(bool Success, string PublicStoreUrl, string Message)> PublishToCentralServerAsync(
        string? centralServerUrl = null,
        CancellationToken ct = default,
        IProgress<string>? progress = null)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is null)
            return (false, string.Empty, "Serviço de publicação na nuvem indisponível.");

        var effectiveCentral = string.IsNullOrWhiteSpace(centralServerUrl)
            ? await TrySyncCentralCatalogUrlFromAdminAsync(ct: ct)
            : centralServerUrl;

        return await _cloudSyncService.PublishToCentralServerAsync(
            effectiveCentral,
            CurrentEmployee?.Email,
            ct,
            progress);
    }

    public async Task<(bool Success, int UpdatedOrdersCount, string Message)> SyncOrdersFromCloudAsync(
        CancellationToken ct = default)
    {
        EnsureAuthenticated();
        if (_cloudSyncService is null)
            return (false, 0, "Sincronização em nuvem indisponível.");

        var res = await _cloudSyncService.PullOrdersFromCloudAsync(
            CurrentEmployee?.EmployeeId ?? Guid.Empty,
            ct);
        _lastOrdersCloudPullAt = DateTimeOffset.UtcNow;
        return res;
    }

    public async Task<MercadoPagoStatusDto> GetMercadoPagoStatusAsync(CancellationToken ct = default)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is null)
        {
            return new MercadoPagoStatusDto(
                false, false, "DirectPix", null, null, null,
                "Serviço de pagamento automático indisponível.");
        }

        return await _cloudSyncService.GetMercadoPagoStatusFromServerAsync(ct);
    }

    public async Task<(bool BrowserOpened, MercadoPagoOAuthStartResponse StartInfo)> ConnectMercadoPagoViaBrowserAsync(
        CancellationToken ct = default)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is null)
        {
            return (false, new MercadoPagoOAuthStartResponse(
                false, null, null, "Serviço de nuvem indisponível."));
        }

        var start = await _cloudSyncService.StartMercadoPagoOAuthOnServerAsync(
            CurrentEmployee?.Email,
            ct);

        if (!start.IsConfigured || string.IsNullOrWhiteSpace(start.AuthorizationUrl))
            return (false, start);

        try
        {
            await Launcher.Default.OpenAsync(new Uri(start.AuthorizationUrl));
            return (true, start);
        }
        catch
        {
            return (false, start);
        }
    }

    public async Task<(bool Success, string Message)> DisconnectMercadoPagoAsync(CancellationToken ct = default)
    {
        EnsureAdminPermission();
        if (_cloudSyncService is null)
            return (false, "Serviço de nuvem indisponível.");

        return await _cloudSyncService.DisconnectMercadoPagoOnServerAsync(ct);
    }

    public async Task<CepAddressLookupDto> LookupCepAsync(string cep, CancellationToken ct = default)
    {
        if (_orderAndShippingService is null)
            return ClothingStore.Shared.Helpers.BrazilShippingCalculator.ResolveRegionFromCep(cep);

        return await _orderAndShippingService.LookupCepAsync(cep, ct);
    }

    public async Task<CorreiosQuoteDto> SimulateCorreiosAsync(
        string? originCep,
        string destCep,
        int weightGrams = 450,
        int lengthCm = 24,
        int widthCm = 18,
        int heightCm = 8,
        CancellationToken ct = default)
    {
        EnsureAuthenticated();
        return await ExecuteWithFallbackAsync(
            () => _apiClient.SimulateCorreiosAsync(originCep, destCep, weightGrams, lengthCm, widthCm, heightCm, ct),
            () => _orderAndShippingService is not null
                ? _orderAndShippingService.SimulateCorreiosForSellerAsync(originCep, destCep, weightGrams, lengthCm, widthCm, heightCm, ct)
                : throw new DomainException("Serviço de cálculo de Correios indisponível."));
    }

    public async Task<IReadOnlyList<StoreOrderDto>> GetOrdersAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();

        if (_cloudSyncService is not null &&
            DateTimeOffset.UtcNow - _lastOrdersCloudPullAt > TimeSpan.FromSeconds(3))
        {
            _lastOrdersCloudPullAt = DateTimeOffset.UtcNow;
            try
            {
                await _cloudSyncService.PullOrdersFromCloudAsync(
                    CurrentEmployee?.EmployeeId ?? Guid.Empty,
                    ct);
            }
            catch
            {
            }
        }

        return await ExecuteWithFallbackAsync(
            () => _apiClient.GetOrdersAsync(ct),
            () => _orderAndShippingService is not null
                ? _orderAndShippingService.GetOrdersAsync(ct)
                : Task.FromResult<IReadOnlyList<StoreOrderDto>>([]));
    }

    public async Task<StoreOrderDto> ConfirmOrderPixAsync(Guid orderId, CancellationToken ct = default)
    {
        EnsureStockPermission();
        var updated = await ExecuteWithFallbackAsync(
            () => _apiClient.ConfirmOrderPixAsync(orderId, ct),
            () => _orderAndShippingService is not null
                ? _orderAndShippingService.ConfirmPixPaymentAsync(orderId, CurrentEmployee!.EmployeeId, ct)
                : throw new DomainException("Serviço de pedidos indisponível."));

        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return updated;
    }

    public async Task<StoreOrderDto> UpdateOrderFulfillmentAsync(Guid orderId, UpdateOrderFulfillmentRequest request, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var updated = await ExecuteWithFallbackAsync(
            () => _apiClient.UpdateOrderFulfillmentAsync(orderId, request, ct),
            () => _orderAndShippingService is not null
                ? _orderAndShippingService.UpdateOrderFulfillmentAsync(orderId, request, ct)
                : throw new DomainException("Serviço de pedidos indisponível."));

        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return updated;
    }

    public async Task<StoreOrderDto> CancelOrderAsync(Guid orderId, string? reason = null, CancellationToken ct = default)
    {
        EnsureStockPermission();
        var updated = await ExecuteWithFallbackAsync(
            () => _apiClient.CancelOrderAsync(orderId, reason, ct),
            () => _orderAndShippingService is not null
                ? _orderAndShippingService.CancelOrderAsync(orderId, CurrentEmployee!.EmployeeId, reason, ct)
                : throw new DomainException("Serviço de pedidos indisponível."));

        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return updated;
    }

    public async Task<SalesReportDto> GetSalesReportAsync(string period = "30d", CancellationToken ct = default)
    {
        EnsureAuthenticated();
        return await ExecuteWithFallbackAsync(
            () => _apiClient.GetSalesReportAsync(period, ct),
            () => _orderAndShippingService is not null
                ? _orderAndShippingService.GetSalesReportAsync(period, ct)
                : throw new DomainException("Serviço de vendas e pedidos indisponível."));
    }

    public async Task<StoreOrderDto> RegisterManualSaleAsync(RegisterManualSaleRequest request, CancellationToken ct = default)
    {
        EnsureStockPermission();
        var created = await ExecuteWithFallbackAsync(
            () => _apiClient.RegisterManualSaleAsync(request, ct),
            () => _orderAndShippingService is not null
                ? _orderAndShippingService.RegisterManualSaleAsync(CurrentEmployee!.EmployeeId, request, ct)
                : throw new DomainException("Serviço de vendas e pedidos indisponível."));

        _cloudSyncService?.TriggerAutoSyncIfEnabled();
        return created;
    }

    public async Task<AdminStoreSettingsDto> SetManualSalesEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        EnsureAdminPermission();
        var current = await GetStoreSettingsAsync();
        var request = new UpdateStoreSettingsRequest
        {
            StoreName = current.StoreName,
            StoreSlug = current.StoreSlug,
            WhatsappNumber = current.WhatsappNumber,
            StoreDescription = current.StoreDescription,
            DefaultLowStockThreshold = current.DefaultLowStockThreshold,
            OnlineBaseUrl = current.OnlineBaseUrl,
            AutoSyncOnlineOnSave = current.AutoSyncOnlineOnSave,
            ManualSalesEnabled = enabled
        };

        return await UpdateStoreSettingsAsync(request);
    }

    private sealed record PendingPlanOrderTicket(
        Guid Id,
        string OrderNumber,
        string ClaimToken,
        string PlanTier,
        int DurationMonths,
        int DurationDays,
        decimal Amount,
        string StoreName,
        string StoreSlug,
        string DesiredDomain,
        string PixKeyUsed,
        string PixBrCode,
        DateTimeOffset CreatedAt,
        string PaymentMethod = "DirectPix",
        string? MercadoPagoCheckoutUrl = null,
        string? MercadoPagoQrCodeBase64 = null,
        string? MercadoPagoPaymentId = null,
        string? MercadoPagoPreapprovalId = null,
        string? BillingServerUrl = null);

    public PlatformSubscriptionOrderDto? GetPendingPlanOrder()
    {
        var ticket = GetPendingPlanOrderTicket();
        if (ticket is null)
            return null;

        return new PlatformSubscriptionOrderDto(
            ticket.Id,
            ticket.OrderNumber,
            ticket.ClaimToken,
            ticket.PlanTier,
            ticket.DurationMonths,
            ticket.DurationDays,
            ticket.Amount,
            ticket.StoreName,
            ticket.StoreSlug,
            ticket.DesiredDomain,
            false,
            CurrentEmployee?.UserId,
            CurrentEmployee?.Username ?? string.Empty,
            CurrentEmployee?.Email ?? string.Empty,
            CurrentEmployee?.FullName ?? string.Empty,
            ticket.PixKeyUsed,
            ticket.PixBrCode,
            "Pendente",
            null,
            null,
            ticket.CreatedAt,
            null,
            null,
            ticket.PaymentMethod == "DirectPix"
                ? "Pedido aguardando confirmação do Pix pelo administrador."
                : "Pedido aguardando confirmação automática do Mercado Pago.",
            ticket.PaymentMethod,
            ticket.MercadoPagoCheckoutUrl,
            ticket.MercadoPagoQrCodeBase64,
            ticket.MercadoPagoPaymentId,
            ticket.MercadoPagoPreapprovalId);
    }

    public void ClearPendingPlanOrder()
    {
        try
        {
            Preferences.Default.Remove(ResolveWorkspacePreferenceKey(PendingPlanOrderPreferenceKey));
        }
        catch
        {
        }
    }

    private PendingPlanOrderTicket? GetPendingPlanOrderTicket()
    {
        try
        {
            var json = Preferences.Default.Get(ResolveWorkspacePreferenceKey(PendingPlanOrderPreferenceKey), string.Empty);
            if (string.IsNullOrWhiteSpace(json))
                return null;
            return JsonSerializer.Deserialize<PendingPlanOrderTicket>(json);
        }
        catch
        {
            return null;
        }
    }

    private void SavePendingPlanOrderTicket(PlatformSubscriptionOrderDto order, string? billingServerUrl = null)
    {
        try
        {
            var ticket = new PendingPlanOrderTicket(
                order.Id,
                order.OrderNumber,
                order.ClaimToken,
                order.PlanTier,
                order.DurationMonths,
                order.DurationDays,
                order.Amount,
                order.StoreName,
                order.StoreSlug,
                order.DesiredDomain,
                order.PixKeyUsed,
                order.PixBrCode,
                order.CreatedAt,
                order.PaymentMethod,
                order.MercadoPagoCheckoutUrl,
                order.MercadoPagoQrCodeBase64,
                order.MercadoPagoPaymentId,
                order.MercadoPagoPreapprovalId,
                billingServerUrl);
            Preferences.Default.Set(ResolveWorkspacePreferenceKey(PendingPlanOrderPreferenceKey), JsonSerializer.Serialize(ticket));
        }
        catch
        {
        }
    }

    private static AdminApiClient CreateCentralBillingClient(string serverUrl)
    {
        var client = new AdminApiClient(RemotePlatformBillingHttpClient);
        client.UpdateBaseAddress(serverUrl);
        return client;
    }

    private string? ResolveCentralBillingServerUrl(AdminStoreSettingsDto? settings = null, bool allowDefaultFallback = true)
    {
        var candidates = new[]
        {
            HasCustomServerUrl ? WhatsAppLinkBuilder.NormalizePublicServerUrl(_apiClient.CurrentBaseAddress) : null,
            LatestAdminCentralServerUrl,
            GoogleCloudSyncService.GetCachedCentralCatalogUrl(CurrentWorkspaceId),
            settings?.CentralCatalogBaseUrl
        };

        foreach (var raw in candidates)
        {
            var normalized = WhatsAppLinkBuilder.NormalizePublicServerUrl(raw);
            if (!string.IsNullOrWhiteSpace(normalized))
                return normalized;
        }

        return allowDefaultFallback ? AppUpdateCatalog.DefaultCentralPlatformServerUrl : null;
    }

    private static async Task<PlatformSubscriptionOrderDto> ExecutePlanOrderWithoutSilentCardRedirectAsync(
        Func<CreatePlatformPlanOrderRequest, CancellationToken, Task<PlatformSubscriptionOrderDto>> createOrderAsync,
        CreatePlatformPlanOrderRequest request,
        CancellationToken ct)
    {
        try
        {
            return await createOrderAsync(request, ct);
        }
        catch (InvalidOperationException ex) when (MercadoPagoPixService.IsCollectorPixKeyMissingError(ex.Message))
        {
            throw new DomainException(MercadoPagoPixService.TranslateMercadoPagoError(ex.Message));
        }
    }

    public async Task<PlatformSubscriptionOrderDto> CreatePlatformPlanPurchaseOrderAsync(
        CreatePlatformPlanOrderRequest request,
        CancellationToken ct = default)
    {
        EnsureAdminPermission();

        var isMercadoPago = !string.Equals(request.PaymentMethod, "DirectPix", StringComparison.OrdinalIgnoreCase);
        if (isMercadoPago)
        {
            var settings = await _employeeAndSettingsService.GetAdminStoreSettingsAsync(ct);
            var centralUrl = ResolveCentralBillingServerUrl(settings);
            if (!string.IsNullOrWhiteSpace(centralUrl))
            {
                var remoteClient = CreateCentralBillingClient(centralUrl);
                var mpCreated = await ExecutePlanOrderWithoutSilentCardRedirectAsync(
                    (req, token) => remoteClient.CreatePlatformPlanOrderAsync(req, token),
                    request,
                    ct);
                SavePendingPlanOrderTicket(mpCreated, centralUrl);
                return mpCreated;
            }
        }

        PlatformSubscriptionOrderDto created;
        if (HasCustomServerUrl || ShouldTryRemoteApi)
        {
            try
            {
                created = await ExecutePlanOrderWithoutSilentCardRedirectAsync(
                    (req, token) => _apiClient.CreatePlatformPlanOrderAsync(req, token),
                    request,
                    ct);
                SavePendingPlanOrderTicket(created, _apiClient.CurrentBaseAddress);
                return created;
            }
            catch (Exception ex) when (IsConnectionOrTimeoutError(ex))
            {
                _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
            }
            catch (Exception ex) when (IsEndpointUnavailableOnHubError(ex))
            {
            }
        }

        if (_subscriptionService is null)
            throw new DomainException("Serviço de pedidos de plano indisponível.");

        created = await ExecutePlanOrderWithoutSilentCardRedirectAsync(
            (req, token) => _subscriptionService.CreatePlanOrderAsync(req, token),
            request,
            ct);
        SavePendingPlanOrderTicket(created);
        return created;
    }

    public async Task<PlatformPlanOrderStatusDto?> CheckAndApplyPendingPlanOrderAsync(
        string? orderNumber = null,
        string? claimToken = null,
        CancellationToken ct = default)
    {
        var ticket = GetPendingPlanOrderTicket();
        var effectiveOrderNumber = string.IsNullOrWhiteSpace(orderNumber) ? ticket?.OrderNumber : orderNumber.Trim();
        var effectiveClaimToken = string.IsNullOrWhiteSpace(claimToken) ? ticket?.ClaimToken : claimToken.Trim();

        if (string.IsNullOrWhiteSpace(effectiveOrderNumber) || string.IsNullOrWhiteSpace(effectiveClaimToken))
            return null;

        PlatformPlanOrderStatusDto? status = null;
        if (!string.IsNullOrWhiteSpace(ticket?.BillingServerUrl) &&
            Uri.TryCreate(ticket.BillingServerUrl, UriKind.Absolute, out _))
        {
            try
            {
                var remoteClient = CreateCentralBillingClient(ticket.BillingServerUrl);
                status = await remoteClient.GetPlatformPlanOrderStatusAsync(effectiveOrderNumber, effectiveClaimToken, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
            }
        }

        if (status is null && (HasCustomServerUrl || ShouldTryRemoteApi))
        {
            try
            {
                status = await _apiClient.GetPlatformPlanOrderStatusAsync(effectiveOrderNumber, effectiveClaimToken, ct);
            }
            catch (Exception ex) when (IsConnectionOrTimeoutError(ex))
            {
                _skipRemoteApiUntil = DateTimeOffset.UtcNow.AddSeconds(60);
            }
            catch (Exception ex) when (IsEndpointUnavailableOnHubError(ex))
            {
            }
        }

        if (status is null && _subscriptionService is not null)
        {
            status = await _subscriptionService.GetPlanOrderStatusAsync(effectiveOrderNumber, effectiveClaimToken, ct);
        }

        if (status is null)
            return null;

        if (status.IsApproved)
        {
            var activated = await _employeeAndSettingsService.ApplyApprovedRemotePlanAsync(
                status,
                CurrentEmployee?.EmployeeId,
                ct);

            ClearPendingPlanOrder();
            _cloudSyncService?.TriggerAutoSyncIfEnabled();
            RaisePlanPopupFromSettings(activated, "purchased", orderNumber: status.OrderNumber, forcePopup: true);
            PlanEntitlementActivated?.Invoke(activated);
            AuthStateChanged?.Invoke();
        }
        else if (string.Equals(status.Status, "Cancelado", StringComparison.OrdinalIgnoreCase))
        {
            ClearPendingPlanOrder();
        }

        return status;
    }

    public async Task<PlatformPlanOrderStatusDto?> TryAutoDeliverPendingPlanAsync(CancellationToken ct = default)
    {
        try
        {
            return await CheckAndApplyPendingPlanOrderAsync(ct: ct);
        }
        catch
        {
            return null;
        }
    }

    private void EnsureAuthenticated()
    {
        if (!IsAuthenticated)
            throw new DomainException("Sessão não autenticada. Faça login para continuar.");
    }

    private void EnsureProductPermission()
    {
        EnsureAuthenticated();
        if (!CanManageProducts)
            throw new DomainException("Seu perfil não possui permissão para cadastrar ou alterar produtos.");
    }

    private void EnsureStockPermission()
    {
        EnsureAuthenticated();
        if (!CanManageStock)
            throw new DomainException("Seu perfil não possui permissão para movimentar o estoque.");
    }

    private void EnsureAdminPermission()
    {
        EnsureAuthenticated();
        if (!IsAdmin)
            throw new DomainException("Acesso restrito ao perfil Administrador / Proprietário.");
    }

    private const string SalesLaunchResetV1040PreferenceKey = "youlink_sales_launch_reset_v1040_done";
    private const string SalesLaunchResetV1040SentinelFileName = ".youlink_sales_reset_v1040.done";

    private static bool HasSavedSessionFallback()
    {
        try
        {
            return Preferences.Default.ContainsKey(SessionStorageKey + "_fallback");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Executa uma única vez na atualização v1.0.40 a limpeza completa dos usuários e lojas de teste
    /// anteriores à versão de vendas, preservando todas as contas criadas a partir da v1.0.40+.
    /// </summary>
    public void EnsurePreSalesV1040CleanReset()
    {
        try
        {
            ExecuteOneTimeSalesLaunchResetAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    public async Task<bool> ExecuteOneTimeSalesLaunchResetAsync(CancellationToken ct = default)
    {
        var prefDone = false;
        try
        {
            prefDone = Preferences.Default.Get(SalesLaunchResetV1040PreferenceKey, false);
        }
        catch
        {
        }

        string? sentinelPath = null;
        if (_workspaceRepository is not null)
        {
            sentinelPath = Path.Combine(_workspaceRepository.BaseStorageDirectory, SalesLaunchResetV1040SentinelFileName);
            if (prefDone && File.Exists(sentinelPath))
            {
                return false;
            }

            if (File.Exists(sentinelPath))
            {
                try
                {
                    Preferences.Default.Set(SalesLaunchResetV1040PreferenceKey, true);
                }
                catch
                {
                }
                return false;
            }
        }
        else if (prefDone)
        {
            return false;
        }

        AccessToken = null;
        CurrentEmployee = null;
        _apiClient.ClearSession();
        ClearSavedSession();

        if (_workspaceRepository is not null)
        {
            await _workspaceRepository.PurgeAllUserAccountsAcrossAllWorkspacesAsync(alsoClearCatalog: true, ct);
            _workspaceRepository.ResetToDefaultWorkspace();
            RefreshActiveWorkspaceState(resetCloudStatus: true);

            try
            {
                Directory.CreateDirectory(_workspaceRepository.BaseStorageDirectory);
                await File.WriteAllTextAsync(sentinelPath!, DateTimeOffset.UtcNow.ToString("O"), ct);
            }
            catch
            {
            }
        }

        try
        {
            Preferences.Default.Set(SalesLaunchResetV1040PreferenceKey, true);
        }
        catch
        {
        }

        AuthStateChanged?.Invoke();
        return true;
    }

    public async Task<(bool Pulled, string Message)> PullStoreSnapshotFromCentralCloudBestEffortAsync(
        bool forceOverwriteLocal = false,
        CancellationToken ct = default)
    {
        if (!IsAuthenticated || _cloudSyncService is null || CurrentEmployee is null)
            return (false, "Faça login para sincronizar sua loja da nuvem.");

        try
        {
            string? passwordHash = null;
            if (_workspaceRepository is not null)
            {
                var user = await _workspaceRepository.GetUserByIdAsync(CurrentEmployee.UserId, ct);
                passwordHash = user?.PasswordHash;
            }

            if (string.IsNullOrWhiteSpace(passwordHash))
                return (false, "Credenciais locais indisponíveis para puxar da nuvem.");

            var settings = await _employeeAndSettingsService.GetAdminStoreSettingsAsync(ct);
            var (pulled, message) = await _cloudSyncService.PullStoreSnapshotFromCloudAsync(
                _employeeAndSettingsService,
                CurrentEmployee.Email,
                CurrentEmployee.EffectiveUsername,
                passwordHash,
                settings.StoreSlug,
                forceOverwriteLocal,
                ct);

            if (pulled)
            {
                InvalidateUiCache();
                var refreshed = await _employeeAndSettingsService.GetAdminStoreSettingsAsync(ct);
                CachedAdminSettings = refreshed;
                PlanEntitlementActivated?.Invoke(refreshed);
                StoreDataChanged?.Invoke();
                AuthStateChanged?.Invoke();
            }

            return (pulled, message);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task PullStoreInBackgroundThrottledAsync(CancellationToken ct = default)
    {
        if (!IsAuthenticated || _cloudSyncService is null)
            return;

        var now = DateTimeOffset.UtcNow;
        if (now - _lastBackgroundStorePullAt < TimeSpan.FromSeconds(25))
            return;

        _lastBackgroundStorePullAt = now;
        try
        {
            await PullStoreSnapshotFromCentralCloudBestEffortAsync(forceOverwriteLocal: false, ct);
        }
        catch
        {
        }
    }

    private async Task WaitBrieflyForPlanSyncOnLoginAsync()
    {
        try
        {
            var refreshTask = Task.WhenAll(
                RefreshPlanFromCentralCloudBestEffortAsync(forceRefresh: true),
                PullStoreSnapshotFromCentralCloudBestEffortAsync(forceOverwriteLocal: false));
            await Task.WhenAny(refreshTask, Task.Delay(TimeSpan.FromMilliseconds(3500)));
        }
        catch
        {
        }
    }

    private static bool IsLocalOrPrivateServerUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (uri.IsLoopback)
            return true;

        if (System.Net.IPAddress.TryParse(uri.Host, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   bytes[0] == 127;
        }

        return false;
    }

    private IReadOnlyList<string> BuildCentralCloudCandidateUrls(AdminStoreSettingsDto? settings = null, bool preferCentralOverCustom = false)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var urls = new List<string>(5);

        void TryAdd(string? raw)
        {
            var normalized = WhatsAppLinkBuilder.NormalizePublicServerUrl(raw);
            if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
                urls.Add(normalized);
        }

        if (!preferCentralOverCustom)
            TryAdd(ResolveCentralBillingServerUrl(settings, allowDefaultFallback: true));

        TryAdd(LatestAdminCentralServerUrl);
        TryAdd(GoogleCloudSyncService.GetCachedCentralCatalogUrl(CurrentWorkspaceId));
        TryAdd(settings?.CentralCatalogBaseUrl);
        TryAdd(AppUpdateCatalog.DefaultCentralPlatformServerUrl);

        if (preferCentralOverCustom)
            TryAdd(ResolveCentralBillingServerUrl(settings, allowDefaultFallback: true));

        return urls;
    }

    public async Task SyncActiveAccountToCloudBestEffortAsync(
        string? previousEmail = null,
        string? previousPasswordHash = null,
        CancellationToken ct = default)
    {
        if (_workspaceRepository is null || CurrentEmployee is null)
            return;

        await SyncAccountByUserIdToCloudAsync(CurrentEmployee.UserId, previousEmail, previousPasswordHash, ct);
    }

    private async Task SyncAccountByUserIdToCloudAsync(
        Guid userId,
        string? previousEmail = null,
        string? previousPasswordHash = null,
        CancellationToken ct = default)
    {
        if (_workspaceRepository is null)
            return;

        try
        {
            var user = await _workspaceRepository.GetUserByIdAsync(userId, ct);
            if (user is null)
                return;

            var employee = await _workspaceRepository.GetEmployeeByUserIdAsync(user.Id, ct);
            var settings = await _workspaceRepository.GetStoreSettingsAsync(ct);

            var candidates = BuildCentralCloudCandidateUrls(null, preferCentralOverCustom: true);
            if (candidates.Count == 0)
                return;

            var storeName = !string.IsNullOrWhiteSpace(settings.StoreName) &&
                !string.Equals(settings.StoreName.Trim(), "Minha Loja", StringComparison.OrdinalIgnoreCase)
                ? settings.StoreName.Trim()
                : null;
            var storeSlug = !string.IsNullOrWhiteSpace(settings.StoreSlug) &&
                !string.Equals(settings.StoreSlug.Trim(), "minha-loja", StringComparison.OrdinalIgnoreCase)
                ? settings.StoreSlug.Trim()
                : null;

            var existingCloudSessionToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
            var dto = new CloudAccountCredentialSyncDto(
                FullName: employee?.FullName ?? user.Username,
                Username: user.Username,
                Email: user.Email,
                PasswordHash: user.PasswordHash,
                Phone: employee?.Phone,
                StoreName: storeName,
                StoreSlug: storeSlug,
                PreviousPasswordHash: previousPasswordHash,
                PreviousEmail: previousEmail,
                CloudSessionToken: existingCloudSessionToken);

            SetPendingCloudAccountSync(true);

            foreach (var baseUrl in candidates)
            {
                if (IsLocalOrPrivateServerUrl(baseUrl) && HasCustomServerUrl &&
                    candidates.Any(u => !IsLocalOrPrivateServerUrl(u)))
                {
                    continue;
                }

                var endpoint = $"{baseUrl.TrimEnd('/')}/api/cloud/accounts/upsert";
                var maxAttempts = IsLocalOrPrivateServerUrl(baseUrl) ? 1 : 2;
                var perAttemptTimeout = IsLocalOrPrivateServerUrl(baseUrl)
                    ? TimeSpan.FromSeconds(4)
                    : TimeSpan.FromSeconds(25);

                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    try
                    {
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeoutCts.CancelAfter(perAttemptTimeout);

                        using var reqMsg = new HttpRequestMessage(HttpMethod.Post, endpoint)
                        {
                            Content = System.Net.Http.Json.JsonContent.Create(dto)
                        };
                        if (!string.IsNullOrWhiteSpace(existingCloudSessionToken))
                        {
                            reqMsg.Headers.TryAddWithoutValidation("X-YouLink-Cloud-Token", existingCloudSessionToken);
                        }

                        using var response = await RemotePlatformBillingHttpClient.SendAsync(reqMsg, timeoutCts.Token);
                        if (response.IsSuccessStatusCode)
                        {
                            try
                            {
                                var rawUpsert = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                                using var doc = JsonDocument.Parse(rawUpsert);
                                if (doc.RootElement.TryGetProperty("cloudSessionToken", out var tokProp) &&
                                    tokProp.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrWhiteSpace(tokProp.GetString()))
                                {
                                    GoogleCloudSyncService.SaveCachedCloudSessionToken(tokProp.GetString(), CurrentWorkspaceId);
                                }
                            }
                            catch
                            {
                            }
                            SetPendingCloudAccountSync(false);
                            return;
                        }

                        if (attempt < maxAttempts && (int)response.StatusCode is 502 or 503 or 504 or 429)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2), ct);
                            continue;
                        }

                        break;
                    }
                    catch (Exception) when (attempt < maxAttempts && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    }
                    catch
                    {
                        break;
                    }
                }
            }
        }
        catch
        {
        }
    }

    private async Task<bool> TryVerifyAndImportAccountFromCentralCloudAsync(
        LoginRequest request,
        CancellationToken ct = default)
    {
        if (_workspaceRepository is null ||
            HasCustomServerUrl ||
            string.IsNullOrWhiteSpace(request.Email) ||
            string.IsNullOrWhiteSpace(request.Password))
        {
            return false;
        }

        var centralUrl = ResolveCentralBillingServerUrl(null, allowDefaultFallback: true);
        if (string.IsNullOrWhiteSpace(centralUrl))
            return false;

        var endpoint = $"{centralUrl.TrimEnd('/')}/api/cloud/accounts/verify-login";
        const int maxAttempts = 2;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

                using var content = System.Net.Http.Json.JsonContent.Create(request);
                using var response = await RemotePlatformBillingHttpClient.PostAsync(endpoint, content, timeoutCts.Token);
                if (response.IsSuccessStatusCode)
                {
                    var raw = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                    var result = JsonSerializer.Deserialize<CloudVerifyLoginResponseDto>(
                        raw,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));

                    if (result?.Verified == true && result.Account is not null)
                    {
                        var hydrated = await _workspaceRepository.UpsertCloudHydratedAccountAsync(
                            result.Account,
                            ct,
                            plainPassword: request.Password);
                        if (hydrated)
                        {
                            var sessionTok = result.CloudSessionToken ?? result.Account.CloudSessionToken;
                            if (!string.IsNullOrWhiteSpace(sessionTok))
                            {
                                GoogleCloudSyncService.SaveCachedCloudSessionToken(sessionTok, CurrentWorkspaceId);
                            }
                            SetCachedCloudEmailVerified(result.IsEmailVerified || result.Account.IsEmailVerified);
                        }
                        return hydrated;
                    }

                    return false;
                }

                if (attempt < maxAttempts &&
                    ((int)response.StatusCode is 502 or 503 or 504 or 429))
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }

                return false;
            }
            catch (Exception) when (attempt < maxAttempts && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private async Task SendClientVipAckBestEffortAsync(
        string centralUrl,
        AdminStoreSettingsDto settings,
        CancellationToken ct = default)
    {
        try
        {
            var payload = new CloudClientVipAckRequest(
                Email: CurrentEmployee?.Email,
                Username: CurrentEmployee?.Username,
                StoreSlug: !string.IsNullOrWhiteSpace(settings.StoreSlug) &&
                           !string.Equals(settings.StoreSlug.Trim(), "minha-loja", StringComparison.OrdinalIgnoreCase)
                    ? settings.StoreSlug.Trim()
                    : null,
                StoreName: !string.IsNullOrWhiteSpace(settings.StoreName) &&
                           !string.Equals(settings.StoreName.Trim(), "Minha Loja", StringComparison.OrdinalIgnoreCase)
                    ? settings.StoreName.Trim()
                    : null,
                AppliedPlanTier: StoreDesignPresets.NormalizePlanTier(settings.PlanTier),
                AppliedExpiresAt: settings.PlanExpiresAt,
                ClientAppVersion: AppUpdateCatalog.CurrentAppVersion);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var endpoint = $"{centralUrl.TrimEnd('/')}/api/cloud/client-vip-ack";
            using var content = System.Net.Http.Json.JsonContent.Create(payload);
            await RemotePlatformBillingHttpClient.PostAsync(endpoint, content, timeoutCts.Token);
        }
        catch
        {
        }
    }

    public async Task<AdminStoreSettingsDto?> RefreshPlanFromCentralCloudBestEffortAsync(
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        AdminStoreSettingsDto? currentSettings = null;
        var popupHandled = false;
        var lockAcquired = false;

        try
        {
            if (!IsAuthenticated)
                return null;

            await _cloudPlanSyncLock.WaitAsync(ct);
            lockAcquired = true;

            if (!IsAuthenticated)
                return null;

            var now = DateTimeOffset.UtcNow;
            if (!forceRefresh && (now - _lastCloudPlanSyncAt) < TimeSpan.FromSeconds(15))
                return null;

            _lastCloudPlanSyncAt = now;

            if (_workspaceRepository is not null && CurrentEmployee is not null && GetPendingCloudAccountSync())
            {
                await SyncAccountByUserIdToCloudAsync(CurrentEmployee.UserId, ct: ct);
            }

            currentSettings = await _employeeAndSettingsService.GetAdminStoreSettingsAsync(ct);
            var candidates = BuildCentralCloudCandidateUrls(currentSettings);
            if (candidates.Count == 0)
                return null;

            var queryParts = new List<string>(7);
            if (!string.IsNullOrWhiteSpace(CurrentEmployee?.Email))
                queryParts.Add($"email={Uri.EscapeDataString(CurrentEmployee.Email.Trim())}");
            if (!string.IsNullOrWhiteSpace(CurrentEmployee?.Username))
                queryParts.Add($"username={Uri.EscapeDataString(CurrentEmployee.Username.Trim())}");
            if (!string.IsNullOrWhiteSpace(currentSettings.StoreSlug) &&
                !string.Equals(currentSettings.StoreSlug.Trim(), "minha-loja", StringComparison.OrdinalIgnoreCase))
            {
                queryParts.Add($"storeSlug={Uri.EscapeDataString(currentSettings.StoreSlug.Trim())}");
            }
            if (!string.IsNullOrWhiteSpace(currentSettings.StoreName) &&
                !string.Equals(currentSettings.StoreName.Trim(), "Minha Loja", StringComparison.OrdinalIgnoreCase))
            {
                queryParts.Add($"storeName={Uri.EscapeDataString(currentSettings.StoreName.Trim())}");
            }

            if (queryParts.Count == 0)
                return null;

            queryParts.Add($"clientPlanTier={Uri.EscapeDataString(StoreDesignPresets.NormalizePlanTier(currentSettings.PlanTier))}");
            if (currentSettings.PlanExpiresAt.HasValue)
                queryParts.Add($"clientPlanExpiresAt={Uri.EscapeDataString(currentSettings.PlanExpiresAt.Value.ToString("O"))}");
            queryParts.Add($"clientAppVersion={Uri.EscapeDataString(AppUpdateCatalog.CurrentAppVersion)}");

            var queryString = string.Join("&", queryParts);
            CloudPlanStatusDto? remotePlan = null;
            string? respondedBaseUrl = null;

            for (var index = 0; index < candidates.Count; index++)
            {
                var baseUrl = candidates[index];
                var isLocal = IsLocalOrPrivateServerUrl(baseUrl);
                var timeout = isLocal
                    ? TimeSpan.FromSeconds(4)
                    : (forceRefresh ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(20));
                var maxAttempts = isLocal ? 1 : (forceRefresh ? 2 : 1);
                var endpoint = $"{baseUrl.TrimEnd('/')}/api/cloud/plan-status?{queryString}";

                CloudPlanStatusDto? candidatePlan = null;
                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    try
                    {
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeoutCts.CancelAfter(timeout);

                        using var response = await RemotePlatformBillingHttpClient.GetAsync(endpoint, timeoutCts.Token);
                        if (response.IsSuccessStatusCode)
                        {
                            var raw = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                            candidatePlan = JsonSerializer.Deserialize<CloudPlanStatusDto>(
                                raw,
                                new JsonSerializerOptions(JsonSerializerDefaults.Web));
                            break;
                        }

                        if (attempt < maxAttempts && (int)response.StatusCode is 502 or 503 or 504 or 429)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2), ct);
                            continue;
                        }

                        break;
                    }
                    catch (Exception) when (attempt < maxAttempts && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    }
                    catch
                    {
                        break;
                    }
                }

                if (candidatePlan is null)
                    continue;

                remotePlan = candidatePlan;
                respondedBaseUrl = baseUrl;

                var candidateTier = StoreDesignPresets.NormalizePlanTier(candidatePlan.PlanTier);
                var isPlainBasic = string.Equals(candidateTier, StoreDesignPresets.PlanBasic, StringComparison.OrdinalIgnoreCase) &&
                                   !candidatePlan.PlanRevokedAt.HasValue &&
                                   !candidatePlan.IsBillingSuspended;
                if (!isPlainBasic || index == candidates.Count - 1)
                    break;
            }

            if (remotePlan is null)
            {
                if (forceRefresh)
                    _lastCloudPlanSyncAt = DateTimeOffset.MinValue;
                return null;
            }

            var (updated, updatedSettings) = await _employeeAndSettingsService.ApplyCloudPlanSyncAsync(
                remotePlan,
                CurrentEmployee?.EmployeeId,
                ct);

            if (!string.IsNullOrWhiteSpace(respondedBaseUrl) &&
                (updated ||
                 !string.Equals(
                     StoreDesignPresets.NormalizePlanTier(currentSettings.PlanTier),
                     StoreDesignPresets.NormalizePlanTier(updatedSettings.PlanTier),
                     StringComparison.OrdinalIgnoreCase)))
            {
                _ = SendClientVipAckBestEffortAsync(respondedBaseUrl, updatedSettings, CancellationToken.None);
            }

            if (updated)
            {
                _cloudSyncService?.TriggerAutoSyncIfEnabled();
                var triggerContext = remotePlan.PlanRevokedAt.HasValue &&
                                     string.Equals(updatedSettings.PlanTier, StoreDesignPresets.PlanBasic, StringComparison.OrdinalIgnoreCase)
                    ? "revoked"
                    : "cloud_sync";
                RaisePlanPopupFromSettings(updatedSettings, triggerContext, forcePopup: triggerContext == "revoked");
                popupHandled = true;
                PlanEntitlementActivated?.Invoke(updatedSettings);
                AuthStateChanged?.Invoke();
                return updatedSettings;
            }

            RaisePlanPopupFromSettings(updatedSettings, "cloud_session", forcePopup: false);
            popupHandled = true;
        }
        catch
        {
            if (forceRefresh)
                _lastCloudPlanSyncAt = DateTimeOffset.MinValue;
        }
        finally
        {
            if (lockAcquired)
                _cloudPlanSyncLock.Release();

            if (!popupHandled && IsAuthenticated && currentSettings is not null)
                RaisePlanPopupFromSettings(currentSettings, "local_session", forcePopup: false);
        }

        return null;
    }

    public void EnsurePlanPopupFromSettings(AdminStoreSettingsDto? settings)
    {
        if (settings is null || !IsAuthenticated)
            return;

        RaisePlanPopupFromSettings(settings, "session", forcePopup: false);
    }

    private void RaisePlanPopupFromSettings(
        AdminStoreSettingsDto settings,
        string triggerContext,
        string? orderNumber = null,
        bool forcePopup = false)
    {
        var now = DateTimeOffset.UtcNow;
        var tier = StoreDesignPresets.NormalizePlanTier(settings.PlanTier);
        var isBasic = string.Equals(tier, StoreDesignPresets.PlanBasic, StringComparison.OrdinalIgnoreCase);
        var isCourtesy = string.Equals(
            settings.ActivePlanBillingKind,
            PlanActivationCode.BillingKindGiftedUnpaid,
            StringComparison.OrdinalIgnoreCase);
        var isExpired = PlanCheckoutGuardHelper.IsPlanExpired(settings.PlanExpiresAt, now);

        UserPlanStatusPopupNotice? notice = null;
        string? onceSignature = null;

        if (settings.IsBillingSuspended)
        {
            notice = new UserPlanStatusPopupNotice(
                Kind: "BillingSuspended",
                Eyebrow: "Assinatura Suspensa",
                Title: "⛔ Conta e Vitrine Desativadas",
                Message: string.IsNullOrWhiteSpace(settings.LastPaymentFailureMessage)
                    ? "A cobrança mensal da sua assinatura não foi paga e o prazo de 5 dias de carência encerrou. Sua conta e sua loja foram pausadas automaticamente. Regularize no Mercado Pago ou resgate um Gift Card para reativar imediatamente."
                    : settings.LastPaymentFailureMessage!,
                PlanTier: tier,
                StoreStatusLabel: "Loja desativada após 5 dias sem pagamento",
                ExpiresAt: settings.PlanExpiresAt,
                GraceEndsAt: settings.BillingGraceEndsAt,
                BillingHint: "Mercado Pago • Assinatura Suspensa");
            onceSignature = $"suspended:{tier}:{settings.PlanExpiresAt:O}";
        }
        else if (settings.BillingGraceEndsAt.HasValue && settings.BillingGraceEndsAt.Value > now)
        {
            var daysLeft = Math.Max(1, (int)Math.Ceiling((settings.BillingGraceEndsAt.Value - now).TotalDays));
            notice = new UserPlanStatusPopupNotice(
                Kind: "BillingGrace",
                Eyebrow: "Carência de Pagamento (até 5 dias)",
                Title: $"⚠️ Renovação Pendente — {daysLeft} dia(s) restante(s)",
                Message: string.IsNullOrWhiteSpace(settings.LastPaymentFailureMessage)
                    ? $"Não identificamos a aprovação da renovação automática no cartão. Sua loja continua funcionando por até {daysLeft} dia(s) (até {settings.BillingGraceEndsAt.Value.ToLocalTime():dd/MM/yyyy}). Após esse prazo sem pagamento, a conta será desativada automaticamente."
                    : settings.LastPaymentFailureMessage!,
                PlanTier: tier,
                StoreStatusLabel: $"Loja funcionando em carência ({daysLeft}d restante(s))",
                ExpiresAt: settings.PlanExpiresAt,
                GraceEndsAt: settings.BillingGraceEndsAt,
                BillingHint: "Cartão / Assinatura Mercado Pago");
            onceSignature = $"grace:{settings.BillingGraceEndsAt.Value:yyyyMMdd}";
        }
        else if (triggerContext == "revoked" && isBasic)
        {
            notice = new UserPlanStatusPopupNotice(
                Kind: "CourtesyRevoked",
                Eyebrow: "Atualização de Plano",
                Title: "ℹ️ VIP Cortesia Removido",
                Message: "O acesso VIP Cortesia da sua conta foi removido pelo administrador da plataforma. Sua conta retornou para o Plano Básico.",
                PlanTier: StoreDesignPresets.PlanBasic,
                StoreStatusLabel: "Plano Básico Ativo",
                ExpiresAt: null,
                GraceEndsAt: null,
                BillingHint: "Cortesia encerrada");
            onceSignature = null;
            try
            {
                Preferences.Default.Remove($"youlink_last_vip_popup_sig_v1_{CurrentWorkspaceId}");
            }
            catch
            {
            }
        }
        else if (forcePopup &&
                 (triggerContext is "purchased" or "redeem") &&
                 !isBasic &&
                 !isExpired)
        {
            if (isCourtesy)
            {
                notice = new UserPlanStatusPopupNotice(
                    Kind: "CourtesyVip",
                    Eyebrow: triggerContext == "redeem" ? "Gift Card Cortesia Resgatado" : "Cortesia Oficial YouLink",
                    Title: $"🎁 VIP Cortesia ({tier}) — Loja Funcionando!",
                    Message: $"Seu acesso VIP Cortesia no plano {tier} está ativo e sua loja online está funcionando normalmente.",
                    PlanTier: tier,
                    StoreStatusLabel: "Loja funcionando normalmente (Cortesia)",
                    ExpiresAt: settings.PlanExpiresAt,
                    GraceEndsAt: null,
                    BillingHint: "VIP Cortesia");
                onceSignature = $"courtesy:{tier}:{settings.PlanExpiresAt:O}";
            }
            else
            {
                notice = new UserPlanStatusPopupNotice(
                    Kind: "PurchasedVip",
                    Eyebrow: "Mercado Pago Confirmado",
                    Title: $"✦ VIP Comprado ({tier}) — Loja Funcionando!",
                    Message: string.IsNullOrWhiteSpace(orderNumber)
                        ? $"Seu plano {tier} comprado no Mercado Pago está ativo e sua loja online está funcionando normalmente."
                        : $"Pagamento do pedido {orderNumber} aprovado no Mercado Pago! Seu plano {tier} foi liberado e sua loja está funcionando normalmente.",
                    PlanTier: tier,
                    StoreStatusLabel: "Loja funcionando normalmente (Plano Pago)",
                    ExpiresAt: settings.PlanExpiresAt,
                    GraceEndsAt: null,
                    BillingHint: "Mercado Pago • Pago");
                onceSignature = $"purchased:{tier}:{settings.PlanExpiresAt:O}";
            }

            if (triggerContext == "cloud_sync" && !string.IsNullOrWhiteSpace(onceSignature))
            {
                try
                {
                    var prefKey = $"youlink_last_vip_popup_sig_v1_{CurrentWorkspaceId}";
                    var lastShownSig = Preferences.Default.Get(prefKey, string.Empty);
                    if (string.Equals(lastShownSig, onceSignature, StringComparison.OrdinalIgnoreCase))
                        return;
                }
                catch
                {
                }
            }
        }

        if (notice is null)
            return;

        if (!forcePopup && !string.IsNullOrWhiteSpace(onceSignature) && !_shownSessionPopupSignatures.Add(onceSignature))
            return;

        if (forcePopup && !string.IsNullOrWhiteSpace(onceSignature))
        {
            _shownSessionPopupSignatures.Add(onceSignature);
            try
            {
                Preferences.Default.Set($"youlink_last_vip_popup_sig_v1_{CurrentWorkspaceId}", onceSignature);
            }
            catch
            {
            }
        }

        ActivePlanPopupNotice = notice;
        PlanPopupNoticeChanged?.Invoke();
    }

    public bool HasSavedGeminiApiKey()
    {
        try
        {
            return !string.IsNullOrWhiteSpace(Preferences.Default.Get(GeminiApiKeyPreferenceKey + "_has", string.Empty));
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> GetSavedGeminiApiKeyAsync()
    {
        try
        {
            var secure = await SecureStorage.Default.GetAsync(GeminiApiKeyPreferenceKey);
            if (!string.IsNullOrWhiteSpace(secure))
                return secure.Trim();
        }
        catch
        {
        }

        try
        {
            var fallback = Preferences.Default.Get(GeminiApiKeyPreferenceKey + "_fallback", string.Empty);
            return string.IsNullOrWhiteSpace(fallback) ? null : fallback.Trim();
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveGeminiApiKeyAsync(string? apiKey)
    {
        var clean = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        try
        {
            if (clean is null)
                SecureStorage.Default.Remove(GeminiApiKeyPreferenceKey);
            else
                await SecureStorage.Default.SetAsync(GeminiApiKeyPreferenceKey, clean);
        }
        catch
        {
        }

        try
        {
            if (clean is null)
            {
                Preferences.Default.Remove(GeminiApiKeyPreferenceKey + "_fallback");
                Preferences.Default.Remove(GeminiApiKeyPreferenceKey + "_has");
            }
            else
            {
                Preferences.Default.Set(GeminiApiKeyPreferenceKey + "_fallback", clean);
                Preferences.Default.Set(GeminiApiKeyPreferenceKey + "_has", "1");
            }
        }
        catch
        {
        }
    }

    public async Task<GeneratedProductCopyDto> GenerateProductMarketingCopyAsync(
        GenerateProductCopyRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var savedKey = await GetSavedGeminiApiKeyAsync();
        var effectiveReq = string.IsNullOrWhiteSpace(request.CustomApiKey) && !string.IsNullOrWhiteSpace(savedKey)
            ? request with { CustomApiKey = savedKey }
            : request;

        if (!string.IsNullOrWhiteSpace(effectiveReq.CustomApiKey))
        {
            return await _aiAssistant.GenerateProductCopyAsync(effectiveReq, ct);
        }

        var candidates = BuildCentralCloudCandidateUrls(null, preferCentralOverCustom: true);
        foreach (var baseUrl in candidates)
        {
            try
            {
                var client = CreateCentralBillingClient(baseUrl);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(IsLocalOrPrivateServerUrl(baseUrl) ? 5 : 25));
                var remote = await client.GenerateProductCopyAsync(effectiveReq, timeoutCts.Token);
                if (remote.UsedLiveGemini)
                    return remote;
            }
            catch
            {
            }
        }

        return await _aiAssistant.GenerateProductCopyAsync(effectiveReq, ct);
    }

    public async Task<RemoteFeatureConfigDto?> FetchRemoteFeatureConfigBestEffortAsync(CancellationToken ct = default)
    {
        var candidates = BuildCentralCloudCandidateUrls(null, preferCentralOverCustom: true);
        foreach (var baseUrl in candidates)
        {
            try
            {
                var client = CreateCentralBillingClient(baseUrl);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(IsLocalOrPrivateServerUrl(baseUrl) ? 4 : 15));
                var config = await client.GetRemoteFeatureConfigAsync(timeoutCts.Token);
                LatestRemoteConfig = config;
                RemoteConfigChanged?.Invoke();
                return config;
            }
            catch
            {
            }
        }

        return LatestRemoteConfig;
    }

    public async Task ReportClientErrorBestEffortAsync(string context, Exception ex, CancellationToken ct = default)
    {
        if (LatestRemoteConfig?.CrashTelemetryEnabled == false)
            return;

        try
        {
            var report = new ClientCrashReportRequest(
                AppName: "YouLink",
                AppVersion: AppUpdateCatalog.CurrentAppVersion,
                Platform: OperatingSystem.IsAndroid() ? "Android" : (OperatingSystem.IsWindows() ? "Windows" : "Other"),
                Context: context,
                ErrorType: ex.GetType().Name,
                ErrorMessage: ex.Message,
                StackTrace: ex.StackTrace,
                AccountHint: CurrentEmployee?.Username);

            var candidates = BuildCentralCloudCandidateUrls(null, preferCentralOverCustom: true);
            foreach (var baseUrl in candidates)
            {
                try
                {
                    var client = CreateCentralBillingClient(baseUrl);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
                    await client.ReportClientErrorAsync(report, timeoutCts.Token);
                    return;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // CHAT INTERNO DO APP (CLIENTES DA VITRINE & SUPORTE YOULINK)
    // =========================================================================

    private static readonly HttpClient ChatHttpClient = new() { Timeout = TimeSpan.FromSeconds(18) };

    private async Task<(string BaseUrl, MerchantChatAuthRequest Auth)> BuildMerchantChatAuthAsync(CancellationToken ct)
    {
        if (!IsAuthenticated || CurrentEmployee is null)
            throw new DomainException("Entre na sua conta para acessar o chat.");

        string? passwordHash = null;
        if (_workspaceRepository is not null)
        {
            var user = await _workspaceRepository.GetUserByIdAsync(CurrentEmployee.UserId, ct);
            passwordHash = user?.PasswordHash;
        }

        if (string.IsNullOrWhiteSpace(passwordHash))
            throw new DomainException("Credenciais da sessão não disponíveis para sincronizar o chat.");

        // Garante que a conta já esteja registrada na nuvem antes de autenticar o chat
        if (GetPendingCloudAccountSync())
        {
            await SyncAccountByUserIdToCloudAsync(CurrentEmployee.UserId, ct: ct);
        }

        var settings = CachedAdminSettings ?? await _employeeAndSettingsService.GetAdminStoreSettingsAsync(ct);
        var slug = string.IsNullOrWhiteSpace(settings.StoreSlug)
            ? WhatsAppLinkBuilder.GenerateStoreSlug(settings.StoreName)
            : settings.StoreSlug;

        var cloudSessionToken = GoogleCloudSyncService.GetCachedCloudSessionToken(CurrentWorkspaceId);
        string? publishToken = null;
        if (_workspaceRepository is not null)
        {
            var rawSettings = await _workspaceRepository.GetStoreSettingsAsync(ct);
            publishToken = rawSettings.CentralPublishToken;
        }
        publishToken ??= GoogleCloudSyncService.GetCachedPublishTokenForWorkspace(slug, CurrentWorkspaceId);

        if (string.IsNullOrWhiteSpace(cloudSessionToken) && string.IsNullOrWhiteSpace(publishToken))
        {
            throw new DomainException("Saia e entre novamente na sua conta (ou publique sua loja em 1 clique) para ativar a sessão segura do chat.");
        }

        var centralUrl = WhatsAppLinkBuilder.NormalizePublicServerUrl(LatestAdminCentralServerUrl);
        if (string.IsNullOrWhiteSpace(centralUrl))
            centralUrl = AppUpdateCatalog.DefaultCentralPlatformServerUrl;

        var auth = new MerchantChatAuthRequest(
            Email: CurrentEmployee.Email,
            Username: CurrentEmployee.EffectiveUsername,
            PasswordHash: null,
            StoreSlug: slug,
            StoreName: settings.StoreName,
            PublishToken: publishToken,
            CloudSessionToken: cloudSessionToken);

        return (centralUrl.TrimEnd('/'), auth);
    }

    private static async Task EnsureChatResponseSucceededAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
            return;

        var serverMsg = await TryReadErrorMessageAsync(resp, ct);
        if (!string.IsNullOrWhiteSpace(serverMsg))
            throw new DomainException(serverMsg);

        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new DomainException("Sua sessão na nuvem expirou ou foi atualizada. Clique em 'Sair' no menu e entre novamente na sua conta.");

        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            throw new DomainException("Esta vitrine ainda não está vinculada a esta conta no servidor. Configure o nome da sua loja em 'Minha Loja' e clique em Publicar.");

        if ((int)resp.StatusCode == 429)
            throw new DomainException("Muitas solicitações seguidas no chat. Aguarde alguns segundos e tente novamente.");

        throw new DomainException($"Não foi possível carregar o chat no momento (HTTP {(int)resp.StatusCode}).");
    }

    public async Task<IReadOnlyList<ChatThreadSummaryDto>> GetMerchantStoreChatThreadsAsync(CancellationToken ct = default)
    {
        var (baseUrl, auth) = await BuildMerchantChatAuthAsync(ct);
        using var resp = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            ChatHttpClient,
            $"{baseUrl}/api/cloud/merchant-chat/threads",
            auth,
            ct);

        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return [];

        await EnsureChatResponseSucceededAsync(resp, ct);
        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<List<ChatThreadSummaryDto>>(resp.Content, cancellationToken: ct)
               ?? [];
    }

    public async Task<ChatThreadDetailDto?> GetMerchantStoreChatThreadDetailAsync(Guid threadId, CancellationToken ct = default)
    {
        var (baseUrl, auth) = await BuildMerchantChatAuthAsync(ct);
        using var resp = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            ChatHttpClient,
            $"{baseUrl}/api/cloud/merchant-chat/threads/{threadId:D}",
            auth,
            ct);

        if (!resp.IsSuccessStatusCode)
            return null;

        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<ChatThreadDetailDto>(resp.Content, cancellationToken: ct);
    }

    public async Task<ChatThreadDetailDto?> SendMerchantStoreChatReplyAsync(Guid threadId, string text, CancellationToken ct = default)
    {
        var (baseUrl, auth) = await BuildMerchantChatAuthAsync(ct);
        using var resp = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            ChatHttpClient,
            $"{baseUrl}/api/cloud/merchant-chat/threads/{threadId:D}/send",
            new MerchantSendChatMessageRequest(auth, text),
            ct);

        await EnsureChatResponseSucceededAsync(resp, ct);
        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<ChatThreadDetailDto>(resp.Content, cancellationToken: ct);
    }

    public async Task<bool> DeleteMerchantStoreChatMessageForMeAsync(Guid threadId, Guid messageId, CancellationToken ct = default)
    {
        var (baseUrl, auth) = await BuildMerchantChatAuthAsync(ct);
        using var resp = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            ChatHttpClient,
            $"{baseUrl}/api/cloud/merchant-chat/threads/{threadId:D}/messages/{messageId:D}/delete-for-me",
            auth,
            ct);

        return resp.IsSuccessStatusCode;
    }

    public async Task<ChatThreadDetailDto?> GetMySupportChatThreadAsync(CancellationToken ct = default)
    {
        var (baseUrl, auth) = await BuildMerchantChatAuthAsync(ct);
        using var resp = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            ChatHttpClient,
            $"{baseUrl}/api/cloud/support-chat/my-thread",
            auth,
            ct);

        await EnsureChatResponseSucceededAsync(resp, ct);
        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<ChatThreadDetailDto>(resp.Content, cancellationToken: ct);
    }

    public async Task<ChatThreadDetailDto?> SendMySupportChatMessageAsync(string text, CancellationToken ct = default)
    {
        var (baseUrl, auth) = await BuildMerchantChatAuthAsync(ct);
        using var resp = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            ChatHttpClient,
            $"{baseUrl}/api/cloud/support-chat/send",
            new MerchantSendChatMessageRequest(auth, text),
            ct);

        await EnsureChatResponseSucceededAsync(resp, ct);
        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<ChatThreadDetailDto>(resp.Content, cancellationToken: ct);
    }

    public async Task<bool> DeleteMySupportChatMessageForMeAsync(Guid threadId, Guid messageId, CancellationToken ct = default)
    {
        var (baseUrl, auth) = await BuildMerchantChatAuthAsync(ct);
        using var resp = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            ChatHttpClient,
            $"{baseUrl}/api/cloud/support-chat/threads/{threadId:D}/messages/{messageId:D}/delete-for-me",
            auth,
            ct);

        return resp.IsSuccessStatusCode;
    }
}

public sealed record UserPlanStatusPopupNotice(
    string Kind,
    string Eyebrow,
    string Title,
    string Message,
    string PlanTier,
    string? StoreStatusLabel = null,
    DateTimeOffset? ExpiresAt = null,
    DateTimeOffset? GraceEndsAt = null,
    string? BillingHint = null);
