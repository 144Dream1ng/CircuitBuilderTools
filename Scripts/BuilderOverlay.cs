using Unity.Mathematics;
using UnityEngine;

namespace CircuitBuilderTools
{
    /// Draws the selection, the paste preview and short messages.
    public class BuilderOverlay : MonoBehaviour
    {
        public BuilderToolsMod Owner;
        public CircuitPanel Panel;
        string message = "";
        float messageUntil;
        GUIStyle style;

        public void Show(string text)
        {
            message = text;
            messageUntil = Time.unscaledTime + 2.5f;
        }

        void OnGUI()
        {
            if (Owner == null) return;
            if (Panel != null) Panel.Draw();
            if (Event.current.type != EventType.Repaint) return;
            if (style == null)
            {
                style = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, alignment = TextAnchor.UpperCenter };
                style.normal.textColor = Color.white;
            }
            style.fontSize = Mathf.Max(14, Screen.height / 45);

            if (Owner.InWorld)
            {
                if (Owner.HasSelection) DrawArea(Owner.SelectionMin, Owner.SelectionMax, new Color(0.3f, 0.8f, 1f));
                if (Owner.Pasting) DrawPaste();
            }
            if (Time.unscaledTime < messageUntil) DrawText(message, Screen.height * 0.12f);
            else if (Owner.InWorld && Owner.Pasting) DrawText("좌클릭: 붙여넣기   R: 회전   F: 좌우 뒤집기   우클릭: 끝내기", Screen.height * 0.12f);
        }

        void DrawPaste()
        {
            int2 offset = Owner.PasteOffset;
            Color wire = new Color(0.4f, 1f, 0.5f, 0.35f);
            Color thing = new Color(1f, 0.85f, 0.3f, 0.55f);
            foreach (PlacedTile tile in Owner.Clipboard.Tiles) Fill(CellRect(tile.Pos + offset, tile.Pos + offset), wire);
            foreach (PlacedObject obj in Owner.Clipboard.Objects)
            {
                int2 cell = new int2(Mathf.RoundToInt(obj.Position.x), Mathf.RoundToInt(obj.Position.z)) + offset;
                Rect r = CellRect(cell, cell);
                Fill(r, thing);
                DrawFacing(r, obj.Facing);
            }
            DrawArea(Owner.ClipMin + offset, Owner.ClipMax + offset, new Color(0.4f, 1f, 0.5f));
        }

        // A bar on the side the object faces.
        static void DrawFacing(Rect r, int2 facing)
        {
            float bar = Mathf.Max(2f, r.width * 0.15f);
            if (facing.y > 0) Fill(new Rect(r.x, r.y, r.width, bar), Color.white);
            else if (facing.y < 0) Fill(new Rect(r.x, r.yMax - bar, r.width, bar), Color.white);
            else if (facing.x > 0) Fill(new Rect(r.xMax - bar, r.y, bar, r.height), Color.white);
            else if (facing.x < 0) Fill(new Rect(r.x, r.y, bar, r.height), Color.white);
        }

        void DrawArea(int2 min, int2 max, Color color)
        {
            Rect r = CellRect(min, max);
            Fill(r, new Color(color.r, color.g, color.b, 0.12f));
            Fill(new Rect(r.x, r.y, r.width, 2f), color);
            Fill(new Rect(r.x, r.yMax - 2f, r.width, 2f), color);
            Fill(new Rect(r.x, r.y, 2f, r.height), color);
            Fill(new Rect(r.xMax - 2f, r.y, 2f, r.height), color);
        }

        static void Fill(Rect rect, Color color)
        {
            Color before = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = before;
        }

        void DrawText(string text, float y)
        {
            Rect rect = new Rect(0f, y, Screen.width, style.fontSize * 3f);
            style.normal.textColor = Color.black;
            GUI.Label(new Rect(rect.x + 2f, rect.y + 2f, rect.width, rect.height), text, style);
            style.normal.textColor = Color.white;
            GUI.Label(rect, text, style);
        }

        static Rect CellRect(int2 min, int2 max)
        {
            Vector2 a = ToGui(new Vector3(min.x - 0.5f, 0f, min.y - 0.5f));
            Vector2 b = ToGui(new Vector3(max.x + 0.5f, 0f, max.y + 0.5f));
            return Rect.MinMaxRect(a.x, b.y, b.x, a.y);
        }

        // Exact inverse of UIMouse.GetMouseGameViewPosition, including our zoom correction.
        static Vector2 ToGui(Vector3 worldPosition)
        {
            Vector3 render = EntityMonoBehaviour.ToRenderFromWorld(worldPosition);
            Vector2 view = Manager.ui.mouse.ToMouseViewSpace(render) * (16f / BuilderInput.Zoom);
            Vector2 middle = new Vector2(Screen.width / 2, Screen.height / 2);
            Vector2 unit = Manager.camera.gameCamera.GetComponent<Pug.RP.PugCamera>().TransformMousePosition(middle + new Vector2(100f, 100f)) / 100f;
            return new Vector2(middle.x + view.x / unit.x, Screen.height - (middle.y + view.y / unit.y));
        }
    }
}
