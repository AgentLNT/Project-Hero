using System;
using System.Collections.Generic;
using ProjectHero.Logic.Grid;
using UnityEngine;
using UnityEngine.Rendering;

namespace ProjectHero.UnityView
{
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class FootprintModelView : MonoBehaviour
    {
        [Serializable]
        private struct Band
        {
            public float Height;
            public float Scale;
            public bool Trim;
        }

        [SerializeField, Range(0.01f, 1)] private float _baseScale = .9f;
        [SerializeField] private Band[] _bands = Array.Empty<Band>();
        [SerializeField] private Color _bodyColor;
        [SerializeField] private Color _trimColor;
        [SerializeField] private Color _topColor;
        private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
        private VolumeSpec _volume;
        private float _sideLength;
        private Mesh _mesh;
        private GridDirection? _facing;

        internal void Configure(VolumeSpec volume, float sideLength)
        {
            _volume = volume ?? throw new ArgumentNullException(nameof(volume));
            _sideLength = sideLength;
            _facing = null;
            if (_mesh == null) _mesh = new Mesh { name = "Environment footprint model" };
            GetComponent<MeshFilter>().sharedMesh = _mesh;
            var renderer = GetComponent<MeshRenderer>();
            var properties = new MaterialPropertyBlock();
            var colors = new[] { _bodyColor, _trimColor, _topColor };
            for (int i = 0; i < colors.Length; i++)
            {
                properties.SetColor(BaseColor, colors[i]);
                renderer.SetPropertyBlock(properties, i);
            }
        }

        internal void ShowFacing(GridDirection facing)
        {
            if (_facing == facing) return;
            var triangles = _volume.Directions[(int)facing].Triangles;
            var top = new List<(GridPoint First, GridPoint Second, GridPoint Third)>();
            var outline = new Dictionary<(GridPoint, GridPoint), (GridPoint From, GridPoint To)>();
            Vector3 center = Vector3.zero;
            foreach (var triangle in triangles)
            {
                var first = new GridPoint(triangle.X - 1, triangle.Y);
                var second = new GridPoint(triangle.X + 1, triangle.Y);
                var third = new GridPoint(triangle.X, triangle.Y + triangle.T);
                if (triangle.T > 0) (second, third) = (third, second);
                top.Add((first, second, third));
                AddEdge(first, second);
                AddEdge(second, third);
                AddEdge(third, first);
                center += PlanePoint(first) + PlanePoint(second) + PlanePoint(third);
            }
            center /= 3f * top.Count;
            bool canInset = true;
            foreach (var edge in outline.Values)
            {
                Vector3 from = PlanePoint(edge.From);
                Vector3 side = PlanePoint(edge.To) - from;
                Vector3 toCenter = center - from;
                // An inset around this center stays inside when it lies on the interior side of each edge.
                if (side.x * toCenter.z - side.z * toCenter.x > 0.0001f) canInset = false;
            }

            var vertices = new List<Vector3>();
            var faces = new[] { new List<int>(), new List<int>(), new List<int>() };
            Quaternion inverseFacing = Quaternion.Euler(0, 30f * (int)facing, 0);
            float bottomHeight = 0;
            float bottomScale = _baseScale;
            foreach (var band in _bands)
            {
                var sides = faces[band.Trim ? 1 : 0];
                foreach (var edge in outline.Values)
                {
                    Vector3 lowerFrom = Point(edge.From, bottomHeight, bottomScale);
                    Vector3 lowerTo = Point(edge.To, bottomHeight, bottomScale);
                    Vector3 upperFrom = Point(edge.From, band.Height, band.Scale);
                    Vector3 upperTo = Point(edge.To, band.Height, band.Scale);
                    Face(sides, lowerFrom, lowerTo, upperTo);
                    Face(sides, lowerFrom, upperTo, upperFrom);
                }
                bottomHeight = band.Height;
                bottomScale = band.Scale;
            }
            foreach (var face in top)
            {
                Face(faces[2], Point(face.First, bottomHeight, bottomScale),
                    Point(face.Second, bottomHeight, bottomScale), Point(face.Third, bottomHeight, bottomScale));
                Face(faces[0], Point(face.First, 0, _baseScale), Point(face.Third, 0, _baseScale), Point(face.Second, 0, _baseScale));
            }

            _mesh.Clear();
            _mesh.indexFormat = vertices.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
            _mesh.SetVertices(vertices);
            _mesh.subMeshCount = faces.Length;
            for (int i = 0; i < faces.Length; i++) _mesh.SetTriangles(faces[i], i);
            _mesh.RecalculateNormals();
            _mesh.RecalculateBounds();
            _facing = facing;

            void AddEdge(GridPoint from, GridPoint to)
            {
                var key = from.CompareTo(to) < 0 ? (from, to) : (to, from);
                if (!outline.Remove(key)) outline.Add(key, (from, to));
            }

            Vector3 Point(GridPoint vertex, float height, float scale)
            {
                var point = Vector3.LerpUnclamped(center, PlanePoint(vertex), canInset ? scale : 1f);
                point.y = height * _sideLength;
                return inverseFacing * point;
            }

            void Face(List<int> indices, Vector3 first, Vector3 second, Vector3 third)
            {
                int start = vertices.Count;
                vertices.Add(first); vertices.Add(second); vertices.Add(third);
                indices.Add(start); indices.Add(start + 1); indices.Add(start + 2);
            }
        }

        private Vector3 PlanePoint(GridPoint point) => new Vector3(
            point.X * _sideLength * .5f, 0, point.Y * _sideLength * Mathf.Sqrt(3) * .5f);

        private void OnDestroy()
        {
            if (_mesh != null) Destroy(_mesh);
        }
    }
}
