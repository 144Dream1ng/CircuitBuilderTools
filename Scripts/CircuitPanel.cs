using System.Collections.Generic;
using UnityEngine;

namespace CircuitBuilderTools
{
    /// The save and load windows. Everything works from the keyboard; the list can also be clicked.
    public class CircuitPanel
    {
        enum Mode { Closed, Save, Load }

        const int VisibleRows = 10;
        const string FieldName = "CircuitName";

        readonly BuilderToolsMod owner;
        Mode mode = Mode.Closed;
        string name = "";
        string confirmOverwrite;
        string note = "";
        List<string> names = new List<string>();
        int selected;
        GUIStyle label;
        GUIStyle field;

        public CircuitPanel(BuilderToolsMod owner)
        {
            this.owner = owner;
        }

        public bool IsOpen { get { return mode != Mode.Closed; } }

        public void OpenSave(string suggestedName)
        {
            mode = Mode.Save;
            name = suggestedName;
            confirmOverwrite = null;
            note = "Enter: 저장   Esc: 취소";
        }

        public void OpenLoad(List<string> saved)
        {
            mode = Mode.Load;
            names = saved;
            selected = 0;
            note = "↑↓: 고르기   Enter: 불러오기   Esc: 취소";
        }

        public void Close()
        {
            mode = Mode.Closed;
        }

        public void Draw()
        {
            if (mode == Mode.Closed) return;
            int size = Mathf.Max(14, Screen.height / 45);
            if (label == null)
            {
                label = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, wordWrap = false };
                label.normal.textColor = Color.white;
                field = new GUIStyle(GUI.skin.textField) { alignment = TextAnchor.MiddleLeft };
            }
            label.fontSize = size;
            field.fontSize = size;

            float row = size * 1.8f;
            int rows = mode == Mode.Save ? 1 : Mathf.Clamp(names.Count, 1, VisibleRows);
            Rect box = new Rect(0f, 0f, size * 26f, row * (rows + 2) + size);
            box.center = new Vector2(Screen.width / 2f, Screen.height / 2f);
            if (Event.current.type == EventType.Repaint)
            {
                Color before = GUI.color;
                GUI.color = new Color(0.05f, 0.07f, 0.12f, 0.95f);
                GUI.DrawTexture(box, Texture2D.whiteTexture);
                GUI.color = before;
            }
            Rect line = new Rect(box.x + size, box.y + size / 2f, box.width - size * 2f, row);

            if (mode == Mode.Save) DrawSave(line, row);
            else DrawLoad(line, row, rows);
        }

        // Enter also finishes a Korean syllable that is still being typed; that press is not a confirmation.
        static bool Pressed(KeyCode key)
        {
            Event e = Event.current;
            if (e.type != EventType.KeyDown || e.keyCode != key || Input.compositionString.Length > 0) return false;
            e.Use();
            return true;
        }

        static bool EnterPressed()
        {
            return Pressed(KeyCode.Return) || Pressed(KeyCode.KeypadEnter);
        }

        void DrawSave(Rect line, float row)
        {
            bool enter = EnterPressed();
            if (Pressed(KeyCode.Escape))
            {
                Close();
                return;
            }
            GUI.Label(line, "회로 저장 - 이름", label);
            line.y += row;
            GUI.SetNextControlName(FieldName);
            name = GUI.TextField(line, name, 40, field);
            GUI.FocusControl(FieldName);
            line.y += row;
            GUI.Label(line, note, label);
            if (!enter) return;

            string clean = CircuitFiles.CleanName(name);
            if (clean.Length == 0) note = "쓸 수 있는 이름을 적어 주세요";
            else if (confirmOverwrite != clean && CircuitFiles.Exists(clean))
            {
                confirmOverwrite = clean;
                note = "같은 이름이 있어요. Enter를 다시 누르면 덮어써요";
            }
            else
            {
                Close();
                owner.SaveCircuit(clean);
            }
        }

        void DrawLoad(Rect line, float row, int rows)
        {
            if (Pressed(KeyCode.Escape))
            {
                Close();
                return;
            }
            int last = Mathf.Max(0, names.Count - 1);
            if (Pressed(KeyCode.UpArrow)) selected--;
            if (Pressed(KeyCode.DownArrow)) selected++;
            if (Event.current.type == EventType.ScrollWheel)
            {
                selected += Event.current.delta.y > 0f ? 1 : -1;
                Event.current.Use();
            }
            selected = Mathf.Clamp(selected, 0, last);
            string chosen = names.Count > 0 && EnterPressed() ? names[selected] : null;

            GUI.Label(line, "회로 불러오기" + (names.Count > 0 ? " (" + (selected + 1) + "/" + names.Count + ")" : ""), label);
            line.y += row;
            int first = Mathf.Clamp(selected - rows / 2, 0, Mathf.Max(0, names.Count - rows));
            for (int i = first; i < first + rows; i++)
            {
                if (i < names.Count)
                {
                    if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && line.Contains(Event.current.mousePosition))
                    {
                        chosen = names[i];
                        Event.current.Use();
                    }
                    GUI.Label(line, (i == selected ? "▶ " : "    ") + names[i], label);
                }
                else GUI.Label(line, "저장한 회로가 없어요", label);
                line.y += row;
            }
            GUI.Label(line, note, label);
            if (chosen == null) return;
            Close();
            owner.LoadCircuit(chosen);
        }
    }
}
