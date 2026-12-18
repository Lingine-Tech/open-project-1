using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UOP1.EditorTools.Replacer
{
	internal class PrefabSelectionTreeView : TreeView<EntityId>
	{
		private static Texture2D prefabOnIcon = EditorGUIUtility.IconContent("Prefab On Icon").image as Texture2D;
		private static Texture2D prefabVariantOnIcon = EditorGUIUtility.IconContent("PrefabVariant On Icon").image as Texture2D;
		private static Texture2D folderIcon = EditorGUIUtility.IconContent("Folder Icon").image as Texture2D;
		private static Texture2D folderOnIcon = EditorGUIUtility.IconContent("Folder On Icon").image as Texture2D;

		private static GUIStyle whiteLabel;
		private static GUIStyle foldout;

		public int RowsCount => rows.Count;
		private Event evt => Event.current;

		public Action<GameObject> onSelectEntry;

		private List<TreeViewItem<EntityId>> rows = new List<TreeViewItem<EntityId>>();
		private HashSet<string> paths = new HashSet<string>();

		private Dictionary<EntityId, RenderTexture> previewCache = new Dictionary<EntityId, RenderTexture>();
		private HashSet<EntityId> renderableItems = new HashSet<EntityId>();

		private GameObjectPreview itemPreview = new GameObjectPreview();
		private GUIContent itemContent = new GUIContent();

		private EntityId selectedId;

		public PrefabSelectionTreeView(TreeViewState<EntityId> state) : base(state)
		{
			foldoutOverride = FoldoutOverride;
			Reload();
		}

		private bool FoldoutOverride(Rect position, bool expandedState, GUIStyle style)
		{
			position.width = Screen.width;
			position.height = 20;
			position.y -= 2;

			expandedState = GUI.Toggle(position, expandedState, GUIContent.none, style);

			return expandedState;
		}

		public void Cleanup()
		{
			foreach (var texture in previewCache.Values)
				Object.DestroyImmediate(texture);
		}

		public bool IsRenderable(EntityId id)
		{
			return renderableItems.Contains(id);
		}

		private void CachePreview(EntityId itemId)
		{
			var copy = new RenderTexture(itemPreview.outputTexture);
			var previous = RenderTexture.active;
			Graphics.Blit(itemPreview.outputTexture, copy);
			RenderTexture.active = previous;
			previewCache.Add(itemId, copy);
		}

		protected override bool CanMultiSelect(TreeViewItem<EntityId> item)
		{
			return false;
		}

		private bool IsPrefabAsset(EntityId id, out GameObject prefab)
		{
			var obj = EditorUtility.EntityIdToObject(id);

			if (obj is GameObject go)
			{
				prefab = go;
				return true;
			}

			prefab = null;
			return false;
		}

		protected override void DoubleClickedItem(EntityId id)
		{
			if (IsPrefabAsset(id, out var prefab))
				onSelectEntry(prefab);
			else
				SetExpanded(id, !IsExpanded(id));
		}

		protected override void KeyEvent()
		{
			var key = evt.keyCode;
			if (key == KeyCode.KeypadEnter || key == KeyCode.Return)
				DoubleClickedItem(selectedId);
		}

		protected override void SelectionChanged(IList<EntityId> selectedIds)
		{
			if (selectedIds.Count > 0)
				selectedId = selectedIds[0];
		}

		protected override TreeViewItem<EntityId> BuildRoot()
		{
			var root = new TreeViewItem<EntityId>(EntityId.None, -1);
			rows.Clear();
			paths.Clear();

			foreach (var guid in AssetDatabase.FindAssets("t:Prefab"))
			{
				var path = AssetDatabase.GUIDToAssetPath(guid);
				var splits = path.Split('/');
				var depth = splits.Length - 2;

				if (splits[0] != "Assets")
					break;

				var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);

				AddFoldersItems(splits);
				AddPrefabItem(asset, depth);
			}

			SetupParentsAndChildrenFromDepths(root, rows);

			return root;
		}

		protected override float GetCustomRowHeight(int row, TreeViewItem<EntityId> item)
		{
			// Hide folders during search
			if (!IsPrefabAsset(item.id, out _) && hasSearch)
				return 0;

			return 20;
		}

		public override void OnGUI(Rect rect)
		{
			if (whiteLabel == null)
				whiteLabel = new GUIStyle(EditorStyles.label) { normal = { textColor = EditorStyles.whiteLabel.normal.textColor } };

			base.OnGUI(rect);
		}

		protected override void RowGUI(RowGUIArgs args)
		{
			var rect = args.rowRect;
			var item = args.item;

			var isRenderable = IsRenderable(item.id);
			var isSelected = IsSelected(item.id);
			var isFocused = HasFocus() && isSelected;
			var isPrefab = IsPrefabAsset(item.id, out var prefab);
			var isFolder = !isPrefab;

			if (isFolder && hasSearch)
				return;

			if (isFolder)
			{
				if (rect.Contains(evt.mousePosition) && evt.type == EventType.MouseUp)
				{
					SetSelection(new List<EntityId> { item.id });
					SetFocus();
				}
			}

			var labelStyle = isFocused ? whiteLabel : EditorStyles.label;
			var contentIndent = GetContentIndent(item);

			customFoldoutYOffset = 2;
			itemContent.text = item.displayName;

			rect.x += contentIndent;
			rect.width -= contentIndent;

			var iconRect = new Rect(rect) { width = 20 };

			if (isPrefab)
			{
				var type = PrefabUtility.GetPrefabAssetType(prefab);
				var onIcon = type == PrefabAssetType.Regular ? prefabOnIcon : prefabVariantOnIcon;

				var labelRect = new Rect(rect);

				if (isRenderable)
				{
					var previewRect = new Rect(rect) { width = 32, height = 32 };

					if (!previewCache.TryGetValue(item.id, out var previewTexture))
					{
						itemPreview.CreatePreviewForTarget(prefab);
						itemPreview.RenderInteractivePreview(previewRect);

						if (itemPreview.outputTexture)
							CachePreview(item.id);
					}

					if (!previewTexture)
						Repaint();
					else
						GUI.DrawTexture(iconRect, previewTexture, ScaleMode.ScaleAndCrop);

					labelRect.x += iconRect.width;
					labelRect.width -= iconRect.width + 24;

					GUI.Label(labelRect, args.label, labelStyle);

					if (isSelected)
					{
						var prefabIconRect = new Rect(iconRect) { x = rect.xMax - 24 };
						GUI.Label(prefabIconRect, isFocused ? onIcon : item.icon);
					}
				}
				else
				{
					itemContent.image = isSelected ? onIcon : item.icon;
					GUI.Label(rect, itemContent, labelStyle);
				}
			}
			else
			{
				itemContent.image = isFocused ? folderOnIcon : folderIcon;
				GUI.Label(rect, itemContent, labelStyle);
			}
		}

		private void AddFoldersItems(string[] splits)
		{
			for (int i = 1; i < splits.Length - 1; i++)
			{
				var split = splits[i];

				var folderPath = string.Join("/", splits, 0, i + 1);
				if (paths.Add(folderPath))
				{
					rows.Add(new TreeViewItem<EntityId>(AssetDatabase.LoadMainAssetAtPath(folderPath).GetEntityId(), i - 1, " " + split) { icon = folderIcon });
				}
			}
		}

		private void AddPrefabItem(GameObject asset, int depth)
		{
			var id = asset.GetEntityId();
			var content = new GUIContent(EditorGUIUtility.ObjectContent(asset, asset.GetType()));

			if (GameObjectPreview.HasRenderableParts(asset))
				renderableItems.Add(id);

			rows.Add(new TreeViewItem<EntityId>(id, depth, content.text)
			{
				icon = content.image as Texture2D
			});
		}
	}
}
