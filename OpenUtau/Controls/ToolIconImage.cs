using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.App.Controls {
    /// <summary>
    /// Lets a piano roll tool button use a custom PNG instead of its built-in vector icon.
    /// Looks for "&lt;DataPath&gt;/PianoRollIcons/&lt;toolClass&gt;.png", e.g. penTool.png.
    /// If the file does not exist, the built-in icon stays visible.
    /// </summary>
    class ToolIconImage : Image {
        public static string IconFolder => System.IO.Path.Combine(PathManager.Inst.DataPath, "PianoRollIcons");

        private ListBoxItem? owner;

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            owner = TemplatedParent as ListBoxItem ?? this.FindAncestorOfType<ListBoxItem>();
            if (owner != null) {
                // The pen tool button changes its class when the sub tool changes.
                owner.Classes.CollectionChanged += OnClassesChanged;
            }
            Apply();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            if (owner != null) {
                owner.Classes.CollectionChanged -= OnClassesChanged;
            }
            owner = null;
            base.OnDetachedFromVisualTree(e);
        }

        private void OnClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) {
            Apply();
        }

        private void Apply() {
            Bitmap? custom = null;
            var toolClass = owner?.Classes.FirstOrDefault(c => c.EndsWith("Tool") && c != "hasSubTool");
            if (toolClass != null) {
                custom = Load(toolClass);
            }
            Source = custom;
            IsVisible = custom != null;
            if (Parent is Panel panel) {
                foreach (var path in panel.Children.OfType<Avalonia.Controls.Shapes.Path>()) {
                    if (path.Name == "PART_ToolIcon") {
                        path.IsVisible = custom == null;
                    }
                }
            }
        }

        private static Bitmap? Load(string name) {
            try {
                var file = System.IO.Path.Combine(IconFolder, name + ".png");
                return File.Exists(file) ? new Bitmap(file) : null;
            } catch (Exception e) {
                Log.Warning(e, $"Failed to load custom piano roll icon {name}.");
                return null;
            }
        }
    }
}
