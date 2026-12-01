using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;

namespace CarCombat
{
    public class MatchHud : MonoBehaviour
    {
        string address = "127.0.0.1";
        string lagText = "0";
        string lossText = "0";
        string status = "Не подключено";

        void Awake()
        {
            Application.runInBackground = true;
            if (GetComponent<AimScope>() == null)
                gameObject.AddComponent<AimScope>();
            if (GetComponent<ReplicationWorld>() == null)
                gameObject.AddComponent<ReplicationWorld>();
        }

        void Start()
        {
            var manager = NetworkManager.Singleton;
            if (manager == null)
                return;
            manager.OnClientConnectedCallback += id => status = "В игре, клиент " + id;
            manager.OnClientDisconnectCallback += id =>
            {
                if (manager.IsServer || id == manager.LocalClientId)
                    status = "Отключено";
            };
        }

        void Update()
        {
            while (SecureUdpProxy.TryTakeLog(out var line))
                Debug.LogWarning(line);
        }

        void OnDestroy()
        {
            SecureUdpProxy.Stop();
        }

        public static Rect Panel => AimScope.Open
            ? new Rect(324f, 12f, 420f, 620f)
            : new Rect(12f, 12f, 420f, 620f);

        public static bool ContainsPointer()
        {
            var pointer = Input.mousePosition;
            pointer.y = Screen.height - pointer.y;
            return Panel.Contains(pointer);
        }

        void OnGUI()
        {
            var previous = GUI.skin.label.fontSize;
            GUI.skin.label.fontSize = 15;
            GUI.skin.button.fontSize = 15;
            GUI.skin.textField.fontSize = 15;
            var panel = Panel;
            GUILayout.BeginArea(new Rect(panel.x, panel.y, panel.width, panel.height), GUI.skin.box);
            GUILayout.Label("Car Combat");

            var manager = NetworkManager.Singleton;
            if (manager == null)
            {
                GUILayout.Label("В сцене нет NetworkManager.");
                GUILayout.EndArea();
                GUI.skin.label.fontSize = previous;
                return;
            }

            if (!manager.IsClient && !manager.IsServer)
                DrawOffline(manager);
            else
                DrawOnline(manager);

            GUILayout.EndArea();
            GUI.skin.label.fontSize = previous;
        }

        void DrawOffline(NetworkManager manager)
        {
            GUILayout.Label(status);
            if (GUILayout.Button("Хост — listen server", GUILayout.Height(32f)))
                StartHost(manager);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Адрес", GUILayout.Width(52f));
            address = GUILayout.TextField(address, GUILayout.Width(140f));
            GUILayout.EndHorizontal();
            if (GUILayout.Button("Клиент", GUILayout.Height(32f)))
                StartClient(manager);

            GUILayout.Label("Снаружи порт 7777 шифруется: X25519 и AES-256-GCM.");
            GUILayout.Label("Сначала хост в этом окне, затем собранный exe как клиент.");
        }

        void StartHost(NetworkManager manager)
        {
            EnsurePayload(manager);
            try
            {
                if (!SecureUdpProxy.StartHost())
                {
                    status = "Порт 7777 занят";
                    return;
                }
            }
            catch (System.Exception ex)
            {
                SecureUdpProxy.Stop();
                status = ex.Message;
                return;
            }

            var transport = manager.GetComponent<UnityTransport>();
            transport.SetConnectionData("127.0.0.1", (ushort)SecureUdpProxy.InternalPort, "127.0.0.1");
            if (!manager.StartHost())
            {
                SecureUdpProxy.Stop();
                status = "Хост не запустился";
                return;
            }

            status = "Хост запущен, UDP зашифрован";
        }

        void StartClient(NetworkManager manager)
        {
            var transport = manager.GetComponent<UnityTransport>();
            EnsurePayload(manager);
            try
            {
                if (!SecureUdpProxy.StartClient(address, out int localPort))
                {
                    status = "Адрес не разобран";
                    return;
                }

                transport.SetConnectionData("127.0.0.1", (ushort)localPort);
                if (manager.StartClient())
                    status = "Шифрованное подключение к " + address;
                else
                {
                    SecureUdpProxy.Stop();
                    status = "Клиент не запустился";
                }
            }
            catch (System.Exception ex)
            {
                SecureUdpProxy.Stop();
                status = ex.Message;
            }
        }

        void Disconnect(NetworkManager manager)
        {
            manager.Shutdown();
            SecureUdpProxy.Stop();
            status = "Отключено";
        }

        static void EnsurePayload(NetworkManager manager)
        {
            var transport = manager.GetComponent<UnityTransport>();
            if (transport == null)
                return;
            int bytes = 256 + (CarSim.BlockCount + 1) / 2;
            if (bytes > transport.MaxPayloadSize)
                transport.MaxPayloadSize = bytes;
        }

        void DrawOnline(NetworkManager manager)
        {
            string role = manager.IsServer ? "Роль: хост (listen server)" : "Роль: клиент";
            GUILayout.Label(role + "  |  " + status);
            var local = LocalCar();
            if (local == null)
            {
                GUILayout.Label("Ожидание машины...");
                DrawEmulation();
                if (GUILayout.Button("Отключиться"))
                    Disconnect(manager);
                return;
            }

            string prediction = local.PredictionEnabled ? "ВКЛ" : "ВЫКЛ";
            GUILayout.Label("Предсказание: " + prediction + "   (F1)");
            var state = local.RenderState;
            GUILayout.Label(
                "Скорость " + state.speed.ToString("0.0")
                + "   блоки " + CarSim.Count(state.blocks) + "/" + CarSim.BlueprintCount
                + "   башня " + state.turret.ToString("0") + "°"
                + "   наклон " + state.pitch.ToString("0") + "°");
            var parts = CarSim.Evaluate(state.blocks);
            GUILayout.Label(
                "Ход " + (parts.drive * 100f).ToString("0") + "%"
                + "   мощность " + parts.power.ToString("0")
                + "   масса " + parts.mass.ToString("0.0"));
            GUILayout.Label("Неподтверждённых команд: " + local.PendingCount);
            var traffic = ReplicationBudget.Measure();
            GUILayout.Label(
                "Репликация 5 с, 1 клиент: "
                + traffic.baselineKbPerSec.ToString("0.00")
                + " → "
                + traffic.optimizedKbPerSec.ToString("0.00")
                + " КБ/с (−"
                + traffic.reductionPercent.ToString("0")
                + "%)");
            if (!string.IsNullOrEmpty(local.Notice))
                GUILayout.Label(local.Notice);

            var shell = Solid.Of(local.SelectedShell);
            GUILayout.Label("Снаряд " + (local.SelectedShell + 1) + ": " + shell.title + "   (клавиши 1, 2…)");
            GUILayout.Label("WASD — газ и руль. Мышь — земля под курсором или воксель чужой машины.");
            GUILayout.Label("ПКМ — прицел: мышь крутит пушку как в шутере, своя машина в окне скрыта.");
            GUILayout.Label("F2 — локально увести машину. F3 — выстрел сквозь кулдаун.");
            if (GUILayout.Button(local.PredictionEnabled ? "Выключить предсказание" : "Включить предсказание"))
                local.SetPrediction(!local.PredictionEnabled);

            DrawEmulation();
            if (!manager.IsServer)
                GUILayout.Label("Задержка и потери действуют на этом клиенте.");
            else
                GUILayout.Label("Хост локальный: эмуляция видна на окне клиента.");

            GUILayout.Label("Канал UDP: X25519, AES-256-GCM, порт 7777.");
            if (GUILayout.Button("Отключиться"))
                Disconnect(manager);
        }

        void DrawEmulation()
        {
            GUILayout.Space(6f);
            GUILayout.Label("Задержка в одну сторону, мс");
            lagText = GUILayout.TextField(lagText);
            GUILayout.Label("Потери пакетов, %");
            lossText = GUILayout.TextField(lossText);
            if (GUILayout.Button("Применить эмуляцию"))
                ApplyEmulation();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("0 мс"))
                ApplyPreset(0, 0);
            if (GUILayout.Button("100 мс"))
                ApplyPreset(100, 0);
            if (GUILayout.Button("180 мс + 4%"))
                ApplyPreset(180, 4);
            GUILayout.EndHorizontal();
        }

        void ApplyPreset(int lag, int loss)
        {
            lagText = lag.ToString();
            lossText = loss.ToString();
            ApplyEmulation();
        }

        void ApplyEmulation()
        {
            int lag = NetEmulation.OneWayLagMs;
            int loss = NetEmulation.LossPercent;
            if (!int.TryParse(lagText, out lag))
                lag = NetEmulation.OneWayLagMs;
            if (!int.TryParse(lossText, out loss))
                loss = NetEmulation.LossPercent;
            NetEmulation.Reset(Mathf.Clamp(lag, 0, 1000), Mathf.Clamp(loss, 0, 100));
            lagText = NetEmulation.OneWayLagMs.ToString();
            lossText = NetEmulation.LossPercent.ToString();
        }

        static CarAvatar LocalCar()
        {
            var cars = FindObjectsByType<CarAvatar>();
            for (int i = 0; i < cars.Length; i++)
            {
                if (cars[i].IsSpawned && cars[i].IsOwner)
                    return cars[i];
            }

            return null;
        }
    }
}
