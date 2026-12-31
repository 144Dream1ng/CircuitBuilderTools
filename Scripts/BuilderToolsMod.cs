using System;
using System.Collections.Generic;
using PugMod;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CircuitBuilderTools
{
    public class BuilderToolsMod : IMod
    {
        const float MinZoom = 0.5f;
        const float MaxZoom = 3f;
        const float ZoomStep = 0.25f;
        public const int MaxSelection = 64;
        const int MaxHistory = 100;
        const int StrokeRadius = 20;
        const float StrokeSettleTime = 0.3f;

        readonly WorldEditor editor = new WorldEditor();
        readonly List<Edit> undo = new List<Edit>();
        readonly List<Edit> redo = new List<Edit>();
        BuilderOverlay overlay;
        CircuitPanel panel;
        float blockUntil;
        string circuitName;

        int2 dragStart;
        bool dragging;
        bool swallowClick;

        // Shift+drag: the item being placed, or null while erasing, and every change since the button went down.
        AreaContent lineItem;
        bool lineKeptItems;
        Edit line;
        int2 lineLast;
        readonly HashSet<int2> lineCells = new HashSet<int2>();

        AreaContent strokeBefore;
        int2 strokeCenter;
        float strokeEndsAt;
        float nextSyncAt;
        bool cameraZoomed;

        public bool InWorld { get; private set; }
        public bool HasSelection { get; private set; }
        public int2 SelectionMin { get; private set; }
        public int2 SelectionMax { get; private set; }
        public bool Pasting { get; private set; }
        public AreaContent Clipboard { get; private set; }

        // As copied. Every turn or mirror starts from here, so going back always restores the original.
        AreaContent copied;
        int2 copiedMin;
        int2 copiedMax;
        bool mirrored;
        int turns;
        public int2 ClipMin { get; private set; }
        public int2 ClipMax { get; private set; }

        public int2 PasteOffset
        {
            get { return MouseTile() - (ClipMin + ClipMax) / 2; }
        }

        public void EarlyInit() { }

        public void Init()
        {
            GameObject host = new GameObject("CircuitBuilderTools");
            Object.DontDestroyOnLoad(host);
            overlay = host.AddComponent<BuilderOverlay>();
            overlay.Owner = this;
            panel = new CircuitPanel(this);
            overlay.Panel = panel;
            API.Server.OnWorldDestroyed += ForgetWorld;
            Debug.Log("[CircuitBuilderTools] ready");
        }

        public void Shutdown()
        {
            API.Server.OnWorldDestroyed -= ForgetWorld;
            BuilderInput.Zoom = 1f;
            BuilderInput.BlockGameButtons = false;
            BuilderInput.OwnRightClick = false;
            if (overlay != null) Object.Destroy(overlay.gameObject);
        }

        public void ModObjectLoaded(Object obj) { }

        public bool CanBeUnloaded() { return true; }

        void ForgetWorld()
        {
            undo.Clear();
            redo.Clear();
            strokeBefore = null;
            line = null;
            HasSelection = false;
            dragging = false;
            Pasting = false;
            panel.Close();
        }

        public void Update()
        {
            if (panel == null) return;
            InWorld = Manager.main != null && Manager.main.player != null && Manager.main.currentSceneHandler != null
                && Manager.main.currentSceneHandler.isInGame;
            if (!InWorld) panel.Close();
            if (panel.IsOpen)
            {
                // Runs out by itself, so the player can never stay locked. It also covers the key that closes the window.
                blockUntil = Time.unscaledTime + 0.15f;
                Manager.input.DisableInput(0.15f);
            }
            bool blocked = Time.unscaledTime < blockUntil;
            bool free = InWorld && !blocked && !Manager.menu.IsAnyMenuActive() && !Manager.ui.isAnyInventoryShowing
                && !Manager.ui.isShowingMap && !Manager.input.textInputIsActive;

            if (!Input.GetMouseButton(0) && !Input.GetMouseButton(1)) swallowClick = false;
            bool ctrl = free && BuilderInput.CtrlHeld;

            if (free) HandleZoom(ctrl);
            ApplyZoom();

            bool lineReady = false;
            if (free)
            {
                lineReady = HandleLine(ctrl);
                TrackStroke(ctrl);
                if (line == null) HandleEditing(ctrl);
            }
            else
            {
                dragging = false;
                BuilderInput.OwnRightClick = false;
                FinishLine();
            }

            BuilderInput.BlockGameButtons = blocked || free && (ctrl || dragging || Pasting || swallowClick || lineReady);
        }

        // ---------- zoom ----------

        void HandleZoom(bool ctrl)
        {
            if (!ctrl) return;
            float change = 0f;
            float wheel = Input.mouseScrollDelta.y;
            if (wheel < 0f || Input.GetKeyDown(KeyCode.Minus) || Input.GetKeyDown(KeyCode.KeypadMinus)) change = ZoomStep;
            if (wheel > 0f || Input.GetKeyDown(KeyCode.Equals) || Input.GetKeyDown(KeyCode.KeypadPlus)) change = -ZoomStep;
            bool reset = Input.GetKeyDown(KeyCode.Alpha0) || Input.GetKeyDown(KeyCode.Keypad0);
            if (change == 0f && !reset) return;

            BuilderInput.Zoom = reset ? 1f : Mathf.Clamp(BuilderInput.Zoom + change, MinZoom, MaxZoom);
            nextSyncAt = 0f;
            overlay.Show("시야 " + Mathf.RoundToInt(BuilderInput.Zoom * 100f) + "%");
        }

        void ApplyZoom()
        {
            if (!InWorld) return;
            float zoom = BuilderInput.Zoom;
            if (zoom != 1f || cameraZoomed) Manager.camera.Zoom(zoom, zoom, 0f);
            cameraZoomed = zoom != 1f;

            if (Time.unscaledTime < nextSyncAt || !editor.Ready) return;
            nextSyncAt = Time.unscaledTime + 0.5f;
            if (zoom > 1f)
            {
                Camera camera = Manager.camera.gameCamera;
                Vector3 center = Manager.main.player.WorldPosition;
                float2 half = new float2(camera.orthographicSize * camera.aspect, camera.orthographicSize);
                editor.WidenSync(new float2(center.x, center.z), half);
            }
            else editor.RestoreSync();
        }

        // ---------- selection, copy, paste, undo ----------

        static int2 MouseTile()
        {
            Vector3 p = EntityMonoBehaviour.ToWorldFromRender(Manager.ui.mouse.GetMouseGameViewPosition());
            return new int2(Mathf.RoundToInt(p.x), Mathf.RoundToInt(p.z));
        }

        void HandleEditing(bool ctrl)
        {
            if (Pasting)
            {
                if (Input.GetMouseButtonDown(1))
                {
                    Pasting = false;
                    swallowClick = true;
                    return;
                }
                if (!ctrl && Input.GetKeyDown(KeyCode.R)) TransformClipboard(mirrored, turns + (ShiftHeld ? 3 : 1));
                // Mirroring what is on screen reverses the turns made so far.
                if (!ctrl && Input.GetKeyDown(KeyCode.F)) TransformClipboard(!mirrored, 4 - turns);
                if (Input.GetMouseButtonDown(0))
                {
                    swallowClick = true;
                    if (CanEdit()) PasteNow();
                }
            }
            else if (ctrl && Input.GetMouseButtonDown(0))
            {
                dragStart = MouseTile();
                dragging = true;
                swallowClick = true;
            }
            else if (ctrl && Input.GetMouseButtonDown(1))
            {
                HasSelection = false;
                swallowClick = true;
            }

            if (dragging)
            {
                int2 end = math.clamp(MouseTile(), dragStart - (MaxSelection - 1), dragStart + (MaxSelection - 1));
                SelectionMin = math.min(dragStart, end);
                SelectionMax = math.max(dragStart, end);
                HasSelection = true;
                if (!Input.GetMouseButton(0)) dragging = false;
            }

            if (!Pasting && !dragging)
            {
                if (Input.GetKeyDown(KeyCode.Delete)) ClearSelection(false);
                else if (ctrl && Input.GetKeyDown(KeyCode.X)) ClearSelection(true);
            }

            if (!ctrl) return;
            if (Input.GetKeyDown(KeyCode.C)) CopyNow();
            else if (Input.GetKeyDown(KeyCode.V)) StartPaste();
            else if (Input.GetKeyDown(KeyCode.S)) OpenSave();
            else if (Input.GetKeyDown(KeyCode.O)) OpenLoad();
            else if (Input.GetKeyDown(KeyCode.Y)) StepHistory(redo, undo, false);
            else if (Input.GetKeyDown(KeyCode.Z))
            {
                if (ShiftHeld) StepHistory(redo, undo, false);
                else StepHistory(undo, redo, true);
            }
        }

        static bool ShiftHeld
        {
            get { return Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift); }
        }

        bool CanEdit()
        {
            if (!editor.Ready)
            {
                overlay.Show("내가 연 월드에서만 쓸 수 있어요");
                return false;
            }
            if (!Manager.main.player.GetLastLocalGodModeState())
            {
                overlay.Show("신 모드를 켜야 쓸 수 있어요");
                return false;
            }
            return true;
        }

        void CopyNow()
        {
            if (!HasSelection)
            {
                overlay.Show("Ctrl+드래그로 영역을 먼저 고르세요");
                return;
            }
            if (!CanEdit()) return;
            SetClipboard(editor.Read(SelectionMin, SelectionMax, true), SelectionMin, SelectionMax);
            overlay.Show("복사: 타일 " + Clipboard.Tiles.Count + "개, 장치 " + Clipboard.Objects.Count + "개");
        }

        // ---------- saved circuits ----------

        void OpenSave()
        {
            if (Clipboard == null || Clipboard.Tiles.Count + Clipboard.Objects.Count == 0)
            {
                overlay.Show("저장하려면 Ctrl+C로 먼저 복사하세요");
                return;
            }
            panel.OpenSave(circuitName ?? "회로 " + DateTime.Now.ToString("yyyy-MM-dd HHmmss"));
        }

        void OpenLoad()
        {
            if (!CanEdit()) return;
            try
            {
                panel.OpenLoad(CircuitFiles.List());
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                overlay.Show("저장 폴더를 읽지 못했어요");
            }
        }

        /// Saves the clipboard the way it currently looks, turns and mirroring included.
        public void SaveCircuit(string name)
        {
            bool saved = false;
            try
            {
                saved = CircuitFiles.Save(name, Clipboard, ClipMin, ClipMax);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            if (saved) circuitName = name;
            overlay.Show(saved ? "저장했어요: " + name : "저장하지 못했어요");
        }

        public void LoadCircuit(string name)
        {
            if (!CanEdit()) return;
            try
            {
                int2 size;
                AreaContent content = CircuitFiles.Load(name, out size);
                int unknown = editor.RemoveUnknown(content);
                SetClipboard(content, int2.zero, size - 1);
                circuitName = name;
                StartPaste();
                if (unknown > 0) overlay.Show("이 게임에 없는 장치 " + unknown + "개는 뺐어요");
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                overlay.Show("불러오지 못했어요. 파일이 손상됐을 수 있어요");
            }
        }

        void SetClipboard(AreaContent content, int2 min, int2 max)
        {
            circuitName = null;
            copied = content;
            copiedMin = min;
            copiedMax = max;
            mirrored = false;
            turns = 0;
            Clipboard = copied;
            ClipMin = copiedMin;
            ClipMax = copiedMax;
        }

        void ClearSelection(bool cut)
        {
            if (!HasSelection)
            {
                overlay.Show("Ctrl+드래그로 영역을 먼저 고르세요");
                return;
            }
            if (!CanEdit()) return;
            FinishStroke();
            int kept;
            Edit edit = editor.Clear(SelectionMin, SelectionMax, out kept);
            string note = kept > 0 ? " (물건이 든 장치 " + kept + "개는 그대로 둠)" : "";
            if (edit.Count == 0)
            {
                overlay.Show((cut ? "잘라낼" : "지울") + " 것이 없어요" + note);
                return;
            }
            Remember(edit);
            if (cut)
            {
                SetClipboard(new AreaContent
                {
                    Tiles = new List<PlacedTile>(edit.RemovedTiles),
                    Objects = new List<PlacedObject>(edit.RemovedObjects)
                }, SelectionMin, SelectionMax);
            }
            HasSelection = false;
            overlay.Show((cut ? "잘라내기" : "삭제") + ": 타일 " + edit.RemovedTiles.Count + "개, 장치 "
                + edit.RemovedObjects.Count + "개" + note);
        }

        void TransformClipboard(bool mirror, int quarterTurns)
        {
            if (!CanEdit()) return;
            bool flipped = mirror != mirrored;
            mirrored = mirror;
            turns = quarterTurns % 4;
            Clipboard = turns == 0 && !mirrored ? copied : editor.Transform(copied, mirrored, turns);
            int2 a = AreaContent.TransformCell(copiedMin, mirrored, turns);
            int2 b = AreaContent.TransformCell(copiedMax, mirrored, turns);
            ClipMin = math.min(a, b);
            ClipMax = math.max(a, b);
            overlay.Show(flipped ? "좌우 뒤집기" : "90° 회전");
        }

        void StartPaste()
        {
            if (Clipboard == null || Clipboard.Tiles.Count + Clipboard.Objects.Count == 0)
            {
                overlay.Show("복사한 내용이 없어요");
                return;
            }
            if (!CanEdit()) return;
            HasSelection = false;
            Pasting = true;
        }

        void PasteNow()
        {
            FinishStroke();
            int skipped;
            Edit edit = editor.Paste(Clipboard, PasteOffset, out skipped);
            Remember(edit);
            int placed = edit.AddedTiles.Count + edit.AddedObjects.Count;
            overlay.Show("붙여넣기 " + placed + "개" + (skipped > 0 ? ", 막힌 자리 " + skipped + "개 건너뜀" : ""));
        }

        void StepHistory(List<Edit> from, List<Edit> to, bool reverse)
        {
            if (!CanEdit()) return;
            FinishStroke();
            if (from.Count == 0)
            {
                overlay.Show(reverse ? "되돌릴 작업이 없어요" : "다시 실행할 작업이 없어요");
                return;
            }
            Edit edit = from[from.Count - 1];
            from.RemoveAt(from.Count - 1);
            int kept;
            editor.Apply(edit, reverse, out kept);
            to.Add(edit);
            overlay.Show((reverse ? "실행 취소" : "다시 실행") + (kept > 0 ? " (물건이 든 장치 " + kept + "개는 그대로 둠)" : ""));
        }

        void Remember(Edit edit)
        {
            if (edit.Count == 0) return;
            undo.Add(edit);
            if (undo.Count > MaxHistory) undo.RemoveAt(0);
            redo.Clear();
        }

        // ---------- placing or erasing along the mouse path ----------

        /// True while Shift would start or continue a line, so the game does not place the item as well.
        bool HandleLine(bool ctrl)
        {
            BuilderInput.OwnRightClick = false;
            if (line == null)
            {
                if (ctrl || !ShiftHeld || Pasting || dragging || swallowClick) return false;
                if (!editor.Ready || !Manager.main.player.GetLastLocalGodModeState()) return false;
                BuilderInput.OwnRightClick = true;
                bool erase = Input.GetMouseButtonDown(1);
                AreaContent item = erase ? null : HeldItem();
                if (!erase && item == null) return false;
                if (!erase && !Input.GetMouseButtonDown(0)) return true;

                FinishStroke();
                lineItem = item;
                lineKeptItems = false;
                line = new Edit();
                lineCells.Clear();
                lineLast = MouseTile();
                swallowClick = true;
            }
            if (!Input.GetMouseButton(lineItem == null ? 1 : 0) || !editor.Ready)
            {
                FinishLine();
                return true;
            }

            List<int2> cells = new List<int2>();
            foreach (int2 cell in Steps(lineLast, MouseTile()))
            {
                lineLast = cell;
                if (lineCells.Add(cell)) cells.Add(cell);
            }
            if (cells.Count == 0) return true;
            Vector3 p = Manager.main.player.WorldPosition;
            int2 feet = new int2(Mathf.RoundToInt(p.x), Mathf.RoundToInt(p.z));
            int kept = 0;
            Edit change = lineItem == null ? editor.EraseAlong(cells, feet, out kept) : editor.PlaceAlong(lineItem, cells, feet);
            if (kept > 0) lineKeptItems = true;
            line.AddedTiles.AddRange(change.AddedTiles);
            line.RemovedTiles.AddRange(change.RemovedTiles);
            line.AddedObjects.AddRange(change.AddedObjects);
            line.RemovedObjects.AddRange(change.RemovedObjects);
            return true;
        }

        void FinishLine()
        {
            if (line == null) return;
            Edit done = line;
            line = null;
            Remember(done);
            if (lineKeptItems) overlay.Show("물건이 든 장치는 그대로 뒀어요");
            lineKeptItems = false;
        }

        AreaContent HeldItem()
        {
            PlayerController player = Manager.main.player;
            if (!EntityUtility.HasComponentData<PlacementCD>(player.entity, player.world)) return null;
            PlacementCD placement = EntityUtility.GetComponentData<PlacementCD>(player.entity, player.world);
            return editor.FromHeldItem(player.GetHeldObject(), placement);
        }

        /// Every cell from a to b, one side step at a time and never diagonally, so wires stay connected.
        public static List<int2> Steps(int2 a, int2 b)
        {
            int2 size = math.abs(b - a);
            int2 step = new int2(b.x < a.x ? -1 : 1, b.y < a.y ? -1 : 1);
            int2 done = int2.zero;
            List<int2> path = new List<int2> { a };
            while (done.x < size.x || done.y < size.y)
            {
                if ((1 + 2 * done.x) * size.y < (1 + 2 * done.y) * size.x) done.x++;
                else done.y++;
                path.Add(a + done * step);
            }
            return path;
        }

        // ---------- recording what the player builds by hand ----------

        // One press-and-release of a mouse button is one undo step: compare the area before and after.
        void TrackStroke(bool ctrl)
        {
            bool pressed = Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1);
            bool held = Input.GetMouseButton(0) || Input.GetMouseButton(1);

            if (pressed && !ctrl && !Pasting && !swallowClick)
            {
                FinishStroke();
                if (editor.Ready && Manager.main.player.GetLastLocalGodModeState())
                {
                    Vector3 p = Manager.main.player.WorldPosition;
                    strokeCenter = new int2(Mathf.RoundToInt(p.x), Mathf.RoundToInt(p.z));
                    strokeBefore = editor.Read(strokeCenter - StrokeRadius, strokeCenter + StrokeRadius, false);
                }
            }
            if (strokeBefore == null) return;
            if (held) strokeEndsAt = Time.unscaledTime + StrokeSettleTime;
            else if (Time.unscaledTime >= strokeEndsAt) FinishStroke();
        }

        void FinishStroke()
        {
            if (strokeBefore == null) return;
            AreaContent before = strokeBefore;
            strokeBefore = null;
            if (!editor.Ready) return;
            AreaContent after = editor.Read(strokeCenter - StrokeRadius, strokeCenter + StrokeRadius, false);
            Remember(WorldEditor.Difference(before, after));
        }
    }
}
