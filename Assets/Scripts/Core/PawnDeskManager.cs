// ===== PawnDeskManager.cs =====
// 修仙商人经营：买（收购客户物品）/ 卖（售出货架物品）/ 拒绝
// 已移除当铺遗留：PawnLedger / PawnTicket / RedemptionScheduler / 收当/赎当/绝当/黑市/报警/谈判
using UnityEngine;
using System.Collections.Generic;
using System.Linq;

public class PawnDeskManager : MonoBehaviour
{
    // ============ Inspector 配置 ============
    [Header("数据资产")]
    public List<AppraisalRuleBase> activeRules = new List<AppraisalRuleBase>();
    public List<ItemDef> itemDatabase = new List<ItemDef>();
    public DayConfig defaultDayConfig;

    [Header("游戏参数")]
    public float startingFunds = 5000f;
    public float maxSpiritEnergy = 100f;      // 灵能（玩家修为，扫描鉴定与AI检测共用）
    public float scanSpiritCost = 10f;        // 普通扫描鉴定的灵能消耗
    public int counterCapacity = 24;          // 柜台货架格子数

    // ============ 运行时子系统 ============
    [HideInInspector] public AppraisalValidator validator;
    [HideInInspector] public PricingEngine pricer;
    [HideInInspector] public DayScheduler dayScheduler;
    // 跨场景持久状态单例：资金/灵能/天数/声望 都在其中，切场景不清零
    public GameStateRuntime gameState => GameStateRuntime.Instance;

    // ============ 资金与货架（取代原 PawnLedger） ============
    // 资金与灵能已提升到 GameStateRuntime.Instance，这里不再声明实例字段
    [HideInInspector] public Inventory counterInventory;    // 柜台货架（收购入库/售出出库）

    // ============ 当前状态 ============
    [HideInInspector] public ClientProfile currentClient;
    [HideInInspector] public ItemInstance selectedItem;       // 客户携带、待收购的物品
    [HideInInspector] public ItemInstance selectedStockItem;  // 货架上待售的物品
    [HideInInspector] public InspectionReport lastReport;
    [HideInInspector] public float lastOffer;                 // 收购估价
    [HideInInspector] public bool isProcessingDay;

    // ============ 实例事件（UI直接回调用） ============
    public System.Action OnDayStarted;
    public System.Action<ClientProfile> OnClientArrived;
    public System.Action<ItemInstance> OnItemSelected;
    public System.Action<InspectionReport, float> OnScanCompleted;
    public System.Action<string> OnDecisionMade;
    public System.Action<ItemInstance> OnItemBought;   // 成功收购
    public System.Action<ItemInstance> OnItemSold;     // 成功售出
    public System.Action<ItemInstance> OnCounterItemPlaced; // 客户物品成功放入柜台（自动估价后）
    public System.Action OnClientItemPlacementChanged; // 客户物品在 窗口/柜台 间移动
    public System.Action OnSpiritEnergyChanged;        // 灵能变动
    public System.Action OnDayEnded;
    public System.Action<string> OnAIDetected;
    public System.Action<AIParasiteData> OnAIDialogueRequested;

    // ============ 初始化 ============
    private void Awake()
    {
        InitializeSystems();
    }

    void Start()
    {
        StartNewDay();
    }

    void InitializeSystems()
    {
        validator = new AppraisalValidator();
        pricer = new PricingEngine();

        // 首次初始化资金与灵能（上限以 Inspector 配置为准）；已初始化则沿用，切场景不重置
        if (!gameState.fundsInitialized)
        {
            gameState.maxSpiritEnergy = maxSpiritEnergy;
            gameState.shopFunds = startingFunds;
            gameState.spiritEnergy = maxSpiritEnergy;
            gameState.fundsInitialized = true;
        }

        dayScheduler = new DayScheduler();

        // 初始化柜台货架容器（收购入库、售出出库）
        counterInventory = InventoryManager.Instance.GetOrCreate("counter", "柜台货架", counterCapacity);

        Debug.Log("修仙商栈系统初始化完成。");
    }

    // ============ 日循环 ============

    public void StartNewDay()
    {
        if (defaultDayConfig == null)
        {
            Debug.LogError("未设置 DayConfig！");
            return;
        }

        dayScheduler.currentDayConfig = defaultDayConfig;
        dayScheduler.currentDayConfig.dayIndex = gameState.currentDay;
        dayScheduler.StartDay(gameState.currentDay);

        isProcessingDay = true;
        // 仅真正进入新的一天时重置灵能；同一天内切场景/重进场景不重置
        if (gameState.currentDay != gameState.spiritResetDay)
        {
            gameState.spiritEnergy = gameState.maxSpiritEnergy;
            gameState.spiritResetDay = gameState.currentDay;
        }

        OnDayStarted?.Invoke();
        OnSpiritEnergyChanged?.Invoke();
        GameEvents.SafeInvoke(GameEvents.OnDayChanged, gameState.currentDay);
        GameEvents.SafeInvoke(GameEvents.OnToastRequested, $"第 {gameState.currentDay} 天开始", "info", 2f);

        Debug.Log($"=== 第 {gameState.currentDay} 天开始 ===");
        ProcessNextClient();
    }

    public void ProcessNextClient()
    {
        if (!isProcessingDay)
        {
            OnDecisionMade?.Invoke("今日已结束。");
            return;
        }

        if (dayScheduler.todayClients.Count == 0)
        {
            EndDay();
            return;
        }

        currentClient = dayScheduler.todayClients[0];
        dayScheduler.todayClients.RemoveAt(0);
        selectedItem = null;
        selectedStockItem = null;
        lastReport = null;
        lastOffer = 0;

        // 顾客刚来：携带的物品一律先放在「窗口」（未估价），待玩家拖到柜台
        foreach (var it in currentClient.broughtItems)
        {
            it.placement = ItemInstance.ItemPlacement.Window;
            it.appraisedOffer = 0f;
        }

        Debug.Log($"客户入店: {currentClient.clientCareer} ({currentClient.clientFaction})");
        OnClientArrived?.Invoke(currentClient);
        GameEvents.SafeInvoke(GameEvents.OnToastRequested, $"客户: {currentClient.clientName}", "info", 1.5f);
    }

    public void EndDay()
    {
        isProcessingDay = false;
        // 灵能不在日末重置，仅在真正日更（StartNewDay 检测跨天）时重置

        OnSpiritEnergyChanged?.Invoke();
        GameEvents.SafeInvoke(GameEvents.OnDayChanged, gameState.currentDay);
        GameEvents.SafeInvoke(GameEvents.OnFundsChanged, gameState.shopFunds, 0f, "日结算");

        OnDayEnded?.Invoke();

        Debug.Log($"=== 第 {gameState.currentDay} 天结束 ===");
        GameEvents.SafeInvoke(GameEvents.OnToastRequested, $"第 {gameState.currentDay} 天结束，资金: {gameState.shopFunds:F0}", "info", 3f);
    }

    public void AdvanceToNextDay()
    {
        gameState.currentDay++;
        StartNewDay();
    }

    // ============ 物品操作 ============

    /// <summary>选中客户携带的物品（用于收购）。按实例引用选中。</summary>
    public void SelectItem(ItemInstance item)
    {
        if (currentClient == null || item == null || !currentClient.broughtItems.Contains(item))
        {
            Debug.LogWarning("无效物品或物品不属于当前客户");
            return;
        }

        selectedItem = item;
        selectedStockItem = null;
        lastReport = null;
        lastOffer = 0;

        Debug.Log($"选中物品: {item.itemName}");
        OnItemSelected?.Invoke(selectedItem);
    }

    /// <summary>选中货架上的物品（用于售出）</summary>
    public void SelectStockItem(int index)
    {
        var items = GetShelfItems();   // 柜台上的玩家物品不占货架位，从可售货架列表选择
        if (index < 0 || index >= items.Count)
        {
            Debug.LogWarning("无效货架索引");
            return;
        }

        selectedStockItem = items[index];
        selectedItem = null;
        lastReport = null;
        lastOffer = 0;

        Debug.Log($"选中待售物品: {selectedStockItem.itemName}");
        OnItemSelected?.Invoke(selectedStockItem);
    }

    // ============ 柜台 / 窗口 放置 ============

    /// <summary>柜台网格固定格数（与 UI 的 CounterSlotCount 保持一致）。</summary>
    public const int CounterGridSize = 10;

    /// <summary>把客户携带的物品放到柜台：自动估价；未指定格位时自动分配首个空格。</summary>
    public void PlaceItemOnCounter(ItemInstance item)
    {
        if (!CanPlaceClientItem(item)) return;
        int slot = FindFreeCounterSlot();
        if (slot < 0)
        {
            GameEvents.SafeInvoke(GameEvents.OnToastRequested, "柜台已满，放不下更多物品", "warning", 1.5f);
            return;
        }
        PlaceItemOnCounterAt(item, slot);
    }

    /// <summary>把客户物品放入柜台指定格位（拖到哪个格进哪个格）；格位被占用则拒绝。</summary>
    public bool PlaceItemOnCounterAt(ItemInstance item, int slot)
    {
        if (!CanPlaceClientItem(item)) return false;
        if (slot < 0 || slot >= CounterGridSize) return false;

        // 该格已被其它物品占用（含客户物品与玩家物品）→ 拒绝
        bool occupied = IsCounterSlotOccupied(slot, item);
        if (occupied)
        {
            GameEvents.SafeInvoke(GameEvents.OnToastRequested, "该柜台格已被占用", "warning", 1.5f);
            return false;
        }

        item.placement = ItemInstance.ItemPlacement.Counter;
        item.counterSlot = slot;
        // 柜台只给标准报价：不折算假货/赃物/危险品，识别异常留给扫描
        item.appraisedOffer = pricer.EstimateStandardOffer(item, dayScheduler.currentDayConfig);

        if (ReferenceEquals(item, selectedItem)) lastOffer = item.appraisedOffer;

        OnClientItemPlacementChanged?.Invoke();
        GameEvents.SafeInvoke(GameEvents.OnToastRequested,
            $"「{item.itemName}」已放入柜台格 {slot + 1}，估价 {item.appraisedOffer:F0}", "info", 2f);

        // 通知 UI 自动弹出/刷新估值面板（名称+估价+购买）
        OnCounterItemPlaced?.Invoke(item);
        return true;
    }

    /// <summary>查找柜台首个空余格位（0~9），满则返回 -1；同时计入客户与玩家物品占用。</summary>
    int FindFreeCounterSlot()
    {
        var used = new HashSet<int>();
        if (currentClient != null)
            foreach (var i in currentClient.broughtItems.Where(i => i.placement == ItemInstance.ItemPlacement.Counter))
                used.Add(i.counterSlot);
        if (counterInventory != null)
            foreach (var i in counterInventory.GetAllItems().Where(i => i.placement == ItemInstance.ItemPlacement.Counter))
                used.Add(i.counterSlot);
        for (int s = 0; s < CounterGridSize; s++)
            if (!used.Contains(s)) return s;
        return -1;
    }

    /// <summary>判断柜台格位是否已被其它物品占用（含客户物品与玩家物品）。</summary>
    bool IsCounterSlotOccupied(int slot, ItemInstance exclude)
    {
        bool byClient = currentClient != null && currentClient.broughtItems.Any(i =>
            i != exclude && i.placement == ItemInstance.ItemPlacement.Counter && i.counterSlot == slot);
        bool byPlayer = counterInventory != null && counterInventory.GetAllItems().Any(i =>
            i != exclude && i.placement == ItemInstance.ItemPlacement.Counter && i.counterSlot == slot);
        return byClient || byPlayer;
    }

    /// <summary>把物品从柜台放回窗口：撤销估价，清除格位。</summary>
    public void MoveItemBackToWindow(ItemInstance item)
    {
        if (!CanPlaceClientItem(item)) return;

        item.placement = ItemInstance.ItemPlacement.Window;
        item.counterSlot = -1;
        item.appraisedOffer = 0f;

        if (ReferenceEquals(item, selectedItem)) lastOffer = 0f;

        OnClientItemPlacementChanged?.Invoke();
        GameEvents.SafeInvoke(GameEvents.OnToastRequested,
            $"「{item.itemName}」已放回窗口", "info", 1.5f);
    }

    bool CanPlaceClientItem(ItemInstance item)
        => item != null && currentClient != null
           && item.owner == ItemInstance.ItemOwnership.Customer
           && currentClient.broughtItems.Contains(item);

    /// <summary>客户携带中、仍在窗口（未估价）的物品。</summary>
    public List<ItemInstance> GetClientWindowItems()
        => currentClient == null ? new List<ItemInstance>()
            : currentClient.broughtItems.Where(i => i.placement == ItemInstance.ItemPlacement.Window).ToList();

    /// <summary>客户携带中、已放到柜台（已自动估价）的物品。</summary>
    public List<ItemInstance> GetClientCounterItems()
        => currentClient == null ? new List<ItemInstance>()
            : currentClient.broughtItems.Where(i => i.placement == ItemInstance.ItemPlacement.Counter).ToList();

    /// <summary>玩家(Merchant)放到柜台上、待出售的物品（来自货架库存）。</summary>
    public List<ItemInstance> GetPlayerCounterItems()
        => counterInventory == null ? new List<ItemInstance>()
            : counterInventory.GetAllItems().Where(i => i.placement == ItemInstance.ItemPlacement.Counter).ToList();

    /// <summary>把玩家(货架)物品放入柜台指定格；售价=卖出价，用于柜台显示与批量出售。</summary>
    public bool PlacePlayerItemOnCounterAt(ItemInstance item, int slot)
    {
        if (item == null || item.owner != ItemInstance.ItemOwnership.Merchant) return false;
        if (counterInventory == null || !counterInventory.Contains(item)) return false;
        if (slot < 0 || slot >= CounterGridSize) return false;

        if (IsCounterSlotOccupied(slot, item))
        {
            GameEvents.SafeInvoke(GameEvents.OnToastRequested, "该柜台格已被占用", "warning", 1.5f);
            return false;
        }

        item.placement = ItemInstance.ItemPlacement.Counter;
        item.counterSlot = slot;
        item.appraisedOffer = pricer.EstimateSellPrice(item, dayScheduler.currentDayConfig);   // 售价

        GameEvents.SafeInvoke(GameEvents.OnToastRequested,
            $"「{item.itemName}」已放入柜台格 {slot + 1}，售价 {item.appraisedOffer:F0}", "info", 2f);
        OnClientItemPlacementChanged?.Invoke();   // 让 UI 重建柜台网格以显示玩家物品
        OnCounterItemPlaced?.Invoke(item);
        return true;
    }

    /// <summary>把玩家(货架)物品放入柜台首个空位。</summary>
    public bool PlacePlayerItemOnCounter(ItemInstance item)
    {
        if (item == null || item.owner != ItemInstance.ItemOwnership.Merchant) return false;
        int slot = FindFreeCounterSlot();
        if (slot < 0)
        {
            GameEvents.SafeInvoke(GameEvents.OnToastRequested, "柜台已满，放不下更多物品", "warning", 1.5f);
            return false;
        }
        return PlacePlayerItemOnCounterAt(item, slot);
    }

    public InspectionReport ScanSelectedItem()
    {
        if (selectedItem == null)
        {
            Debug.LogWarning("未选中物品");
            return null;
        }

        // 扫描鉴定消耗灵能
        if (gameState.spiritEnergy < scanSpiritCost)
        {
            Debug.LogWarning("灵能不足，无法扫描鉴定");
            GameEvents.SafeInvoke(GameEvents.OnToastRequested, "灵能不足，无法扫描鉴定！", "warning", 2f);
            return null;
        }

        lastReport = validator.RunInspection(
            selectedItem, currentClient,
            dayScheduler.currentDayConfig,
            activeRules
        );

        // 柜台给的是标准报价；扫描后按扫描报价重估（假货/赃物/危险品折价，让价格反映真伪）
        bool isCounterCustomer = selectedItem.owner == ItemInstance.ItemOwnership.Customer
                                 && selectedItem.placement == ItemInstance.ItemPlacement.Counter;
        if (isCounterCustomer)
        {
            selectedItem.appraisedOffer = pricer.EstimateScannedOffer(selectedItem, dayScheduler.currentDayConfig);
            lastOffer = selectedItem.appraisedOffer;
        }
        else
        {
            lastOffer = pricer.EstimateOffer(selectedItem, dayScheduler.currentDayConfig);
        }

        // 扫描后柜台估价可能变化（假货折价），刷新窗口/柜台列表显示最新价格
        if (isCounterCustomer) OnClientItemPlacementChanged?.Invoke();

        // 扣除扫描消耗的灵能
        gameState.spiritEnergy = Mathf.Max(0f, gameState.spiritEnergy - scanSpiritCost);
        OnSpiritEnergyChanged?.Invoke();
        GameEvents.SafeInvoke(GameEvents.OnToastRequested, $"灵能剩余: {gameState.spiritEnergy:F0}", "info", 1.5f);

        Debug.Log($"扫描完成: {selectedItem.itemName}");
        if (lastReport.HasIssue)
        {
            foreach (var f in lastReport.findings)
            {
                Debug.Log($"  [异常] {f}");
                GameEvents.SafeInvoke(GameEvents.OnAIMessage, $"扫描异常: {f}");
            }
        }
        else
        {
            Debug.Log("  [正常] 未发现异常");
            GameEvents.SafeInvoke(GameEvents.OnAIMessage, "扫描完成，未发现异常");
        }

        OnScanCompleted?.Invoke(lastReport, lastOffer);
        return lastReport;
    }

    // ============ 决策（买 / 卖 / 拒绝） ============

    public enum DecisionType { Reject, Report }

    public string ExecuteDecision(DecisionType decision)
    {
        string resultMessage;
        switch (decision)
        {
            case DecisionType.Report:  resultMessage = ExecuteReject();   break;
            default:                resultMessage = ExecuteReject(); break;
        }

        OnDecisionMade?.Invoke(resultMessage);
        return resultMessage;
    }

    /// <summary>收购客户物品：付款并放入柜台货架</summary>
    //string ExecuteBuy()
    //{
    //    if (selectedItem == null) return "未选中物品，无法收购。";
    //    if (selectedItem.owner != ItemInstance.ItemOwnership.Customer) return "该物品不属于客户，无法收购。";
    //    if (selectedItem.placement != ItemInstance.ItemPlacement.Counter) return "请先将物品放到柜台估价。";

    //    float cost = selectedItem.appraisedOffer;
    //    if (cost <= 0) return "无法估价，请先将物品放到柜台。";
    //    if (shopFunds < cost) return "资金不足，无法收购。";
    //    if (counterInventory == null || counterInventory.IsFull) return "货架已满，无法收购。";

    //    shopFunds -= cost;
    //    selectedItem.owner = ItemInstance.ItemOwnership.Merchant;

    //    if (!counterInventory.Add(selectedItem))
    //    {
    //        shopFunds += cost; // 入库失败回滚
    //        return "货架已满，无法收购。";
    //    }
    //    currentClient?.broughtItems.Remove(selectedItem);
    //    selectedItem.placement = ItemInstance.ItemPlacement.Shelf;   // 已入库货架，清出柜台
    //    selectedItem.counterSlot = -1;

    //    GameEvents.SafeInvoke(GameEvents.OnFundsChanged, shopFunds, -cost, "收购");
    //    GameEvents.SafeInvoke(GameEvents.OnPlaySFX, "buy_success", 0.8f);

    //    var bought = selectedItem;
    //    selectedItem = null;
    //    lastReport = null;
    //    lastOffer = 0;

    //    OnItemBought?.Invoke(bought);
    //    return $"收购成功！支出 {cost:F0}，已收入货架。";
    //}

    /// <summary>一次性收购柜台上所有客户物品：合并估价总额付款并全部入库。</summary>
    public string ExecuteBuyAll()
    {
        var items = GetClientCounterItems();
        if (items == null || items.Count == 0) return "柜台上没有可收购的物品。";

        // 校验：全部需为客户物品且已放柜台估价
        foreach (var it in items)
        {
            if (it.owner != ItemInstance.ItemOwnership.Customer)
                return "存在不属于客户的物品，无法收购。";
            if (it.placement != ItemInstance.ItemPlacement.Counter)
                return "请先将物品放到柜台估价。";
            if (it.appraisedOffer <= 0)
                return "存在无法估价的物品，无法收购。";
        }

        float total = items.Sum(it => it.appraisedOffer);
        if (gameState.shopFunds < total) return $"资金不足，收购需 {total:F0} 信用点。";
        if (counterInventory == null) return "货架已满，无法收购。";
        if (counterInventory.FreeSlotCount < items.Count)
            return "货架空间不足，无法一次性收购全部。";

        foreach (var it in items)
        {
            it.owner = ItemInstance.ItemOwnership.Merchant;
            if (!counterInventory.Add(it))
                return "货架已满，部分物品未能收购。";
            currentClient?.broughtItems.Remove(it);
            it.placement = ItemInstance.ItemPlacement.Shelf;   // 已入库货架，清出柜台
            it.counterSlot = -1;
        }

        gameState.shopFunds -= total;
        GameEvents.SafeInvoke(GameEvents.OnFundsChanged, gameState.shopFunds, -total, "收购");
        GameEvents.SafeInvoke(GameEvents.OnPlaySFX, "buy_success", 0.8f);

        selectedItem = null;
        selectedStockItem = null;
        lastReport = null;
        lastOffer = 0;

        if (items.Count > 0) OnItemBought?.Invoke(items[items.Count - 1]);
        return $"收购成功！支出 {total:F0}，已收入货架 {items.Count} 件。";
    }

    /// <summary>一次性出售柜台上所有玩家物品：按售价总额收款并全部出库。</summary>
    public string ExecuteSellAll()
    {
        var items = GetPlayerCounterItems();
        if (items == null || items.Count == 0) return "柜台上没有可出售的物品。";
        if (currentClient == null) return "没有客户在店，无法出售。";

        float total = 0f;
        foreach (var it in items)
        {
            if (counterInventory == null || !counterInventory.Contains(it)) return "该物品不在货架上。";
            total += pricer.EstimateSellPrice(it, dayScheduler.currentDayConfig);
        }

        foreach (var it in items)
        {
            counterInventory.Remove(it);
            it.placement = ItemInstance.ItemPlacement.Shelf;
            it.counterSlot = -1;
        }

        gameState.shopFunds += total;
        GameEvents.SafeInvoke(GameEvents.OnFundsChanged, gameState.shopFunds, total, "售出");
        GameEvents.SafeInvoke(GameEvents.OnPlaySFX, "sell_success", 0.8f);

        selectedItem = null;
        selectedStockItem = null;
        lastReport = null;
        lastOffer = 0;

        if (items.Count > 0) OnItemSold?.Invoke(items[items.Count - 1]);
        return $"售出 {items.Count} 件！收入 {total:F0}。";
    }

    /// <summary>售出货架物品：从货架移除并收款</summary>
    //string ExecuteSell()
    //{
    //    if (selectedStockItem == null) return "未选中待售物品。";
    //    if (currentClient == null) return "没有客户在店。";
    //    if (counterInventory == null || !counterInventory.Contains(selectedStockItem)) return "该物品不在货架上。";

    //    float price = pricer.EstimateSellPrice(selectedStockItem, dayScheduler.currentDayConfig);
    //    string itemName = selectedStockItem.itemName;

    //    if (!counterInventory.Remove(selectedStockItem))
    //        return "售出失败。";

    //    shopFunds += price;
    //    GameEvents.SafeInvoke(GameEvents.OnFundsChanged, shopFunds, price, "售出");
    //    GameEvents.SafeInvoke(GameEvents.OnPlaySFX, "sell_success", 0.8f);

    //    var sold = selectedStockItem;
    //    selectedStockItem = null;

    //    OnItemSold?.Invoke(sold);
    //    return $"售出 {itemName}！收入 {price:F0}。";
    //}

    /// <summary>拒绝交易：清空当前选中</summary>
    string ExecuteReject()
    {
        selectedItem = null;
        selectedStockItem = null;
        lastReport = null;
        lastOffer = 0;
        return "已拒绝交易。";
    }

    // ============ 查询 ============
    public List<ItemInstance> GetCounterItems()
        => counterInventory != null ? counterInventory.GetAllItems() : new List<ItemInstance>();

    /// <summary>货架可出售物品：已放到柜台上的玩家物品不占货架位（显示与选择都用此列表，保持下标一致）。</summary>
    public List<ItemInstance> GetShelfItems()
        => counterInventory != null
            ? counterInventory.GetAllItems().Where(i => i.placement != ItemInstance.ItemPlacement.Counter).ToList()
            : new List<ItemInstance>();

    /// <summary>是否为货架上正在陈列的物品（在库且不在柜台上）。</summary>
    public bool IsShelfItem(ItemInstance item)
        => item != null && counterInventory != null
           && counterInventory.Contains(item)
           && item.placement != ItemInstance.ItemPlacement.Counter;

    /// <summary>
    /// 货架内部排序：把 item 移到 targetIndex 这个序号位置（与占该序号的物品互换格位）。
    /// targetIndex 越界或 &lt;0 视为「移到末尾」。排序结果以库存格位顺序体现，触发 Changed → UI 刷新。
    /// </summary>
    public bool MoveShelfItemTo(ItemInstance item, int targetIndex)
    {
        if (!IsShelfItem(item)) return false;

        var shelf = GetShelfItems();
        int from = shelf.IndexOf(item);
        if (from < 0) return false;
        if (shelf.Count < 2) return true;

        int to = (targetIndex < 0 || targetIndex >= shelf.Count) ? shelf.Count - 1 : targetIndex;
        if (to == from) return true;   // 落在自己身上：无需移动，按成功处理（不弹提示）

        var target = shelf[to];
        int slotA = counterInventory.slots.FindIndex(s => !s.IsEmpty && ReferenceEquals(s.item, item));
        int slotB = counterInventory.slots.FindIndex(s => !s.IsEmpty && ReferenceEquals(s.item, target));
        if (slotA < 0 || slotB < 0) return false;

        return counterInventory.Swap(slotA, slotB);
    }

    public int GetCounterCount()
        => counterInventory != null ? counterInventory.UsedSlots : 0;

    public int GetClientCounterCount()
        => GetClientCounterItems().Count;

    public float GetShopFunds() => gameState.shopFunds;
    public int GetCurrentDay() => gameState.currentDay;
    public float GetReputation() => gameState.reputation;
    public float GetWantedLevel() => gameState.wantedLevel;
    public float GetSpiritEnergy() => gameState.spiritEnergy;
    public float GetMaxSpiritEnergy() => gameState.maxSpiritEnergy;
}
