using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using COM3D2.MotionTimelineEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace COM3D2.ModItemExplorer.Plugin
{
    internal sealed class ModelThumbnailCache
    {
        private const int Size = 128;
        private readonly Dictionary<string, Texture2D> textures =
            new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        private static string GetPath(string fileName)
        {
            using (var hash = SHA256.Create())
            {
                var bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(fileName.ToLowerInvariant()));
                return Path.Combine(Path.Combine(PluginUtils.PluginConfigDirPath, "Thumbnails"),
                    BitConverter.ToString(bytes).Replace("-", "") + ".png");
            }
        }

        public Texture2D Get(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return null;
            if (textures.TryGetValue(fileName, out var cached)) return cached;

            textures[fileName] = null;
            Texture2D texture = null;
            try
            {
                var path = GetPath(fileName);
                if (!File.Exists(path)) return null;
                var data = File.ReadAllBytes(path);
                texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (texture.LoadImage(data) && texture.width == Size && texture.height == Size)
                {
                    texture.wrapMode = TextureWrapMode.Clamp;
                    textures[fileName] = texture;
                    return texture;
                }
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("サムネイルの読み込みに失敗しました。{0} {1}", fileName, e.Message);
            }
            if (texture != null) Object.Destroy(texture);
            return null;
        }

        public void CaptureOnce(string fileName, GameObject model)
        {
            if (string.IsNullOrEmpty(fileName) || Get(fileName) != null) return;
            try
            {
                var texture = Render(model);
                if (texture == null) return;
                textures[fileName] = texture;

                var path = GetPath(fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("サムネイルの撮影または保存に失敗しました。{0} {1}", fileName, e.Message);
            }
        }

        public void Clear()
        {
            foreach (var texture in textures.Values)
            {
                if (texture != null) Object.Destroy(texture);
            }
            textures.Clear();
        }

        private static Texture2D Render(GameObject model)
        {
            var layers = new Dictionary<GameObject, int>();
            var bounds = new Bounds();
            foreach (var renderer in model.GetComponentsInChildren<Renderer>())
            {
                if (!renderer.enabled || !(renderer is MeshRenderer || renderer is SkinnedMeshRenderer)) continue;
                if (layers.Count == 0) bounds = renderer.bounds;
                else bounds.Encapsulate(renderer.bounds);
                layers[renderer.gameObject] = renderer.gameObject.layer;
            }

            var radius = bounds.extents.magnitude;
            if (radius <= 0f || float.IsNaN(radius) || float.IsInfinity(radius)) return null;

            int used = 0;
            foreach (var renderer in Object.FindObjectsOfType<Renderer>())
            {
                used |= 1 << renderer.gameObject.layer;
            }
            int layer = 31;
            while (layer >= 0 && (used & (1 << layer)) != 0) layer--;
            if (layer < 0) return null;

            var previous = RenderTexture.active;
            var cameraObject = new GameObject("ModItemExplorer Thumbnail");
            Camera camera = null;
            RenderTexture target = null;
            Texture2D texture = null;
            try
            {
                camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.clear;
                camera.cullingMask = 1 << layer;
                camera.useOcclusionCulling = false;
                camera.orthographic = true;
                camera.aspect = 1f;
                camera.transform.rotation = Quaternion.Euler(20f, -30f, 0f);
                camera.transform.position = bounds.center - camera.transform.forward * (radius * 2f);
                camera.nearClipPlane = radius * 0.1f;
                camera.farClipPlane = radius * 4f;
                camera.orthographicSize = radius * 1.05f;

                target = RenderTexture.GetTemporary(Size, Size, 24, RenderTextureFormat.ARGB32);
                camera.targetTexture = target;
                foreach (var go in layers.Keys) go.layer = layer;
                camera.Render();
                RenderTexture.active = target;
                texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                texture.Apply();
                foreach (var pixel in texture.GetPixels32())
                {
                    if (pixel.a != 0) return texture;
                }
                Object.Destroy(texture);
                return null;
            }
            catch
            {
                if (texture != null) Object.Destroy(texture);
                throw;
            }
            finally
            {
                foreach (var entry in layers)
                {
                    if (entry.Key != null) entry.Key.layer = entry.Value;
                }
                RenderTexture.active = previous;
                if (camera != null) camera.targetTexture = null;
                cameraObject.SetActive(false);
                Object.Destroy(cameraObject);
                if (target != null) RenderTexture.ReleaseTemporary(target);
            }
        }
    }
}
