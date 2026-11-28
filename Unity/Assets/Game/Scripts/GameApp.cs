using System.Collections;
using System.Collections.Generic;
using UnityEngine;

using LitJson;
using Game.Datas.Excels;
using System.Threading.Tasks;
using UnityEngine.Networking;
using System.Text;
using Game.Datas.Messages;
using UnityEditor.Experimental.GraphView;


public class GameApp : UnitySingleton<GameApp>
{
    public void Init() {
        
        MessageFactory.Instance.InitMeesagePool();
        MessageDispatcher.Instance.Init();
        
        GMEventProcesserCenter.Instance.Init();


        GM_BuffMgr.Instance.Init(); 
        GM_SkillMgr.Instance.Init();

        GM_BonuesMgr.Instance.Init();
        GM_DataMgr.Instance.Init();
        GM_EffectMgr.Instance.Init();

        // 与RPG2D Demo优化相关，非必须
        MovieClipSpriteMgr.Instance.Init(); // 解决2D Demo 帧动画在创建时候卡的问题;
    }

    public IEnumerator EnterGame() { // 进入游戏
        Debug.Log("EnterGame ...");
        // SoundMgr.Instance.PlayMusic("Sounds/bgm");
        // this.EnterLoginScene();
        this.EnterServerZoneSelectScene();

        Debug.Log("End Game");

        /*
        string url = "http://127.0.0.1:6090/GuestLogin";
        var msg = new ReqGuestLogin();
        msg.guestKey = "hello";
        var msgBody = SerializerHelper.PBEncoder(msg);
        HttpUtils.Post(url, null, msgBody, (err, data) => {
            Debug.Log(data);
        });
        */

        yield break;
    }


    public async void EnterServerZoneSelectScene() {
        GM_DataMgr.Instance.machineId = 0;
        await ServerZoneMgr.Instance.Init(); // 从服务器上拉取服务器列表;
        UIMgr.Instance.ShowUIView("GUI/Prefabs/UISelectServerZone");
    }

    public void EnterLoginScene() {
        GM_DataMgr.Instance.machineId = 0;
        UIMgr.Instance.RemoveAllViews();
        UIMgr.Instance.ShowUIView("GUI/Prefabs/UILogin");
    }

    public void EnterHomeScene() {
        // 进入游戏场景以后，再回来，游戏地图场景没有被删除掉;   
        // end
        GM_DataMgr.Instance.machineId = 0;
        UIMgr.Instance.RemoveAllViews();
        UIMgr.Instance.ShowUIView("GUI/Prefabs/UIHome");
    }

    public async void EnterRoomFightScene() {
        // GM_DataMgr.Instance.SetMachineIdWithLogicEntry(5);
        await SceneMgr.Instance.RunScene("Scenes/World");
        int mapId = GM_DataMgr.Instance.zid;
        MapConfig config = ExcelDataMgr.Instance.GetConfigData<MapConfig>(mapId.ToString());

        var mapPrefab = await ResMgr.Instance.AwaitGetAsset<GameObject>(config.assetUrl);
        if (mapPrefab != null)
        {
            var map = GameObject.Instantiate(mapPrefab);
            map.name = mapPrefab.name;
            if (mapId == 10002)
            {
                map.AddComponent<RoomFightMgr>();
                RoomFightMgr.Instance.Init();
            }

        }

        UIMgr.Instance.ShowUIView("GUI/Prefabs/UIRoomFight");
        UIMgr.Instance.RemoveUIView("GUI/Prefabs/UILoading");
    }

    public async void EnterFrameSyncWorldScene() {
        // GM_DataMgr.Instance.SetMachineIdWithLogicEntry(8);
        // 游戏世界
        await SceneMgr.Instance.RunScene("Scenes/WorldFrameSync");
        int mapId = GM_DataMgr.Instance.zid;
        GameObject.Find("World").AddComponent<WorldFrameSyncMgr>().Init(mapId);
        UIMgr.Instance.ShowUIView("GUI/Prefabs/UIWorld");
        // end


        // 组队界面  UITeamUp,相关操作
        UIMgr.Instance.ShowUIView("GUI/Prefabs/UITeamUp");
        // end

        UIMgr.Instance.RemoveUIView("GUI/Prefabs/UILoading");
    }

    public async void EnterWorldRVOScene(bool indep) {
        await SceneMgr.Instance.RunScene("Scenes/WorldRVO");
        int mapId = (indep) ? GM_DataMgr.Instance.zid / 10 : GM_DataMgr.Instance.zid; // 注意地图副本与地图的zid的关联;
                                                                                      // MapConfig config = ExcelDataMgr.Instance.GetConfigData<MapConfig>(mapId.ToString());
                                                                                      // 正式项目，根据这个mapId, ===>配置===》所在的资源
        var mapPrefab = await ResMgr.Instance.AwaitGetAsset<GameObject>("Maps/Prefabs/20003");
        if (mapPrefab != null)
        {
            var map = GameObject.Instantiate(mapPrefab);
            map.name = mapPrefab.name;
            map.transform.SetParent(GameObject.Find("World").transform, false);
            if (indep)
            {
                // GM_DataMgr.Instance.SetMachineIdWithLogicEntry(7);
                map.AddComponent<RVOWorldIndepMgr>();
                RVOWorldIndepMgr.Instance.Init(mapId);
            }
            else
            {
                // GM_DataMgr.Instance.SetMachineIdWithLogicEntry(4);
                map.AddComponent<RVOWorldMgr>();
                RVOWorldMgr.Instance.Init(mapId);
            }

        }

        UIMgr.Instance.ShowUIView("GUI/Prefabs/UIWorld");
        UIMgr.Instance.RemoveUIView("GUI/Prefabs/UILoading");
    }

    public async void EnterWorld2DScene(bool Indep = false)
    {
        await SceneMgr.Instance.RunScene("Scenes/World2D");
        int mapId = (Indep) ? GM_DataMgr.Instance.zid / 10 : GM_DataMgr.Instance.zid;
        MapConfig config = ExcelDataMgr.Instance.GetConfigData<MapConfig>(mapId.ToString());

        var mapPrefab = await ResMgr.Instance.AwaitGetAsset<GameObject>(config.assetUrl);
        if (mapPrefab != null) {
            var map = GameObject.Instantiate(mapPrefab);
            map.name = mapPrefab.name;
            map.transform.SetParent(GameObject.Find("MapCanvas/MapStage").transform, false);
            if (!Indep) {
                // GM_DataMgr.Instance.SetMachineIdWithLogicEntry(3);
                map.AddComponent<WorldRPG2DMgr>();
                WorldRPG2DMgr.Instance.Init(mapId);
            }
            else {
                // GM_DataMgr.Instance.SetMachineIdWithLogicEntry(6);
                map.AddComponent<WorldRPG2DIndepMgr>();
                WorldRPG2DIndepMgr.Instance.Init(mapId);
            }
        }

        UIMgr.Instance.ShowUIView("GUI/Prefabs/UIWorld");
        UIMgr.Instance.RemoveUIView("GUI/Prefabs/UILoading");
    }

    public async void EnterCityScene()
    {
        await SceneMgr.Instance.RunScene("Scenes/World");
        int mapId = GM_DataMgr.Instance.zid;
        MapConfig config = ExcelDataMgr.Instance.GetConfigData<MapConfig>(mapId.ToString());

        var mapPrefab = await ResMgr.Instance.AwaitGetAsset<GameObject>(config.assetUrl);
        if (mapPrefab != null)
        {
            var map = GameObject.Instantiate(mapPrefab);
            map.name = mapPrefab.name;
            if (mapId == 20001)
            {
                // GM_DataMgr.Instance.SetMachineIdWithLogicEntry(2);
                map.AddComponent<WorldCityMgr>();
                WorldCityMgr.Instance.Init(mapId);
            }
        }

        UIMgr.Instance.ShowUIView("GUI/Prefabs/UIWorld");
        UIMgr.Instance.RemoveUIView("GUI/Prefabs/UILoading");
    }

    public async void EnterStdRoomScene() {
        
        await SceneMgr.Instance.RunScene("Scenes/Room");
        GameObject.Find("GameCanvas/Room").AddComponent<RoomMgr>();
        RoomMgr.Instance.Init();        

        UIMgr.Instance.ShowUIView("GUI/Prefabs/UIStdRoom");
        UIMgr.Instance.RemoveUIView("GUI/Prefabs/UILoading");
    }

    public void EnterLoadingScene(int nextSceneId) {
        UIMgr.Instance.RemoveAllViews();
        UILoading_UICtrl uiLoading = (UILoading_UICtrl)UIMgr.Instance.ShowUIView("GUI/Prefabs/UILoading");
        uiLoading.SetNextScene(nextSceneId);

        EventMgr.Instance.Emit((int)EventType.UI, (int)GMEvent.UIProgress, 1.0f);
    }

    public void PullingPlayerData(long openId = 0) {
        // 加载游戏数据的命令
        PlayerProxy.Instance.DoReqPullingPlayerDataAction(openId);
        // end
    }

    public void EnterSelectScene() {
        UIMgr.Instance.RemoveUIView("GUI/Prefabs/UILogin");
        UIMgr.Instance.ShowUIView("GUI/Prefabs/UISelectRole");
    }

    IEnumerator TestGame() {

        // 测试同步资源加载
        /*TextAsset t = ResMgr.Instance.LoadAssetSync<TextAsset>("Datas/fragment");
        Debug.Log(t.text);
        */
        // end


        // 异步加载资源
        /*var h = ResMgr.Instance.LoadAssetAsync<TextAsset>("Datas/fruit.csv");
        yield return h;
        t = h.AssetObject as TextAsset;
        h.Dispose();
        Debug.Log(t.text);*/
        // end

        // 测试场景加载
        yield return SceneMgr.Instance.IE_RunScene("Scenes/main.unity");
        // SceneMgr.Instance.RunScene("Scenes/main");
        // end
        /*
        // 测试Log日志
        Debugger.Log("test 1");
        Debugger.Log("test 2");
        Debugger.Log("test 3");
        Debugger.Log("test 4");
        Debugger.Log("test 5");
        */

        /*
        // 事件触发测试
        EventMgr.Instance.AddListener("test", this.OnTestCall);
        EventMgr.Instance.RemoveListener("test", this.OnTestCall);
        EventMgr.Instance.Emit("test", 77777);
        */

        /*
        // Timer测试
        TimerMgr.Instance.ScheduleOnce((object udata)=> {
            Debug.Log("one time ####");
        }, 5f);

        int timerID = TimerMgr.Instance.Schedule((object udata) => {
            Debug.Log("repeat time ####");
        }, -1, 1f, 5f);


        TimerMgr.Instance.ScheduleOnce((object udata) => {
            Debug.Log("cancel time ####");
            TimerMgr.Instance.UnShedule(timerID);
        }, 10f);
        // end
        */

        /*
        // 测试声音
        SoundMgr.Instance.PlayOneShot("Sounds/bestReward");
        // end
        */
        /*
        // Json序列化与反序列化的测试
        UserLogin userLogin = new UserLogin();
        userLogin.uname = "blake";
        userLogin.upwd = "123456";
        userLogin.status = -101;
        // end

        // 序列化
        string jsonStr = JsonMapper.ToJson(userLogin);
        Debug.Log(jsonStr);
        // end

        // 反序列化
        string jsonFileStr = ResMgr.Instance.LoadAssetSync<TextAsset>("Datas/JsonText").text;
        JsonData jsonData = JsonMapper.ToObject(jsonFileStr);
        // end
        JsonData resCode = jsonData["rst"]["rstMsg"].ToString();
        string resCodestring = ((string)resCode);
        Debug.Log(resCodestring);
        */
        /*
        ExcelDataMgr.Instance.ReadConfigData<fragment>(null, false);
        fragment data = ExcelDataMgr.Instance.GetConfigData<fragment>("3");
        Debug.Log(data.ID); // 100401
        */

        /*
        // http 测试,测试百度
        HttpUtils.Get("https://www.baidu.com", null, (string err, object body)=> { 
            if(err == null) {
                Debug.Log(body);
            }
        });
        */

        /*
        // 节点池测试
        NodePoolMgr.Instance.AddNodePool("Models/Cube.prefab", 10);
        GameObject cube = NodePoolMgr.Instance.Get("Models/Cube.prefab");

        Transform parent = GameObject.Find("Directional Light").transform;
        cube.transform.SetParent(parent, false);
        cube.transform.position = new Vector3(10, 10, 10);

        TimerMgr.Instance.ScheduleOnce((object udata) => {
            NodePoolMgr.Instance.Recycle("Models/Cube.prefab", cube);
        }, 5);
        // end
        */


        // 测试UI
        // UIMgr.Instance.ShowUIView("GUI/Prefabs/UIHome");

        yield break;
    }

    /*private void OnTestCall(string uname, object udata) {
        Debug.Log("OnTestCall");
        Debug.Log(udata);
    }*/
}
