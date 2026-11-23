using System;
using System.Collections.Generic;
using UnityEngine;
using DV.CabControls;
using DV.CabControls.Spec;
using DV.Interaction;
using DV.InventorySystem;
using DV.ThingTypes;
using AITraffic.Compat;
using AITraffic.Navigation;

namespace AITraffic.Workers.Paperwork
{
    public enum ItinerarySheetStatus
    {
        Draft,
        Active,
        Completed,
        Cancelled
    }

    public class ItineraryLegDraft
    {
        public StationController DestinationStation;
        public RailTrack DestinationTrack;
        public bool IsAutoSelectedTrack;
        public float DwellSeconds;
        public int SetOutCutCount;
        public float EstimatedDistance;
        public double EstimatedFee;
    }

    public class WorkerItinerarySheetData
    {
        public string SheetId;
        public TrainCar LeadLocomotive;
        public string LocoId;
        public int ConsistCarCount;
        public float ConsistLength;
        public float ConsistMass;
        public string OriginStationName;
        public string OriginTrackName;
        public readonly List<ItineraryLegDraft> Legs = new List<ItineraryLegDraft>();
        public TurnaroundPlan PrecomputedFirstLegPlan;
        public RailTrack PrecomputedFirstLegAutoTrack;
        public string TurnaroundBadge;
        public double EstimatedTotalFee;
        public float EstimatedTotalDistance;
    }

    internal struct ConsoleStopRow
    {
        public int Index;
        public bool IsSelected;
        public bool IsFinal;
        public string YardId;
        public string TrackLabel;
        public string DwellLabel;
        public int SetOutCutCount;
        public bool HasPreview;
        public float PreviewDistanceKm;
        public double PreviewFee;
    }

    internal struct ConsoleScreenSnapshot
    {
        public string StationYardId;
        public string StationName;
        public bool IsStandby;
        public bool ShowAllValley;
        public string LocoHeader;
        public string ConsistSummary;
        public ConsoleStopRow[] Stops;
        public string ActiveStopDetail;
        public string PlannerNote;
        public bool PreviewPending;
        public int PendingDotFrame;
        public bool PreviewReady;
        public string PreviewError;
        public string TurnaroundBadge;
        public float TotalDistanceKm;
        public double TotalFee;
        public double WalletMoney;
    }

    /// <summary>
    /// Pure procedural pixel-bitmap renderer and read-only DV JobOverview template extractor
    /// for diegetic 3D dispatch terminals and physical itinerary sheets.
    /// </summary>
    internal static class DispatchPaperRenderer
    {
        private static bool _templateChecked;
        private static bool _hasTemplate;
        private static Mesh _cachedPaperMesh;
        private static Vector3 _cachedMeshLocalPos = Vector3.zero;
        private static Quaternion _cachedMeshLocalRot = Quaternion.identity;
        private static Vector3 _cachedMeshLocalScale = Vector3.one;
        private static InventoryItemSpec _cachedItemSpec;
        private static DV.CabControls.Spec.Item _cachedSpecItem;
        private static Mesh s_itinerarySheetMesh;
        private static Mesh s_consoleScreenMesh;
        private static Mesh s_unitCardMesh;
        private static Color32[] s_consolePixels;

        // Compact 5x7 uppercase bitmap glyphs (5 bits per row, 7 rows; MSB left)
        private static readonly Dictionary<char, byte[]> Glyphs = new Dictionary<char, byte[]>
        {
            { ' ', new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 } },
            { 'A', new byte[] { 0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 } },
            { 'B', new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E } },
            { 'C', new byte[] { 0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E } },
            { 'D', new byte[] { 0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C } },
            { 'E', new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F } },
            { 'F', new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10 } },
            { 'G', new byte[] { 0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F } },
            { 'H', new byte[] { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 } },
            { 'I', new byte[] { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E } },
            { 'J', new byte[] { 0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C } },
            { 'K', new byte[] { 0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11 } },
            { 'L', new byte[] { 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F } },
            { 'M', new byte[] { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 } },
            { 'N', new byte[] { 0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11 } },
            { 'O', new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E } },
            { 'P', new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10 } },
            { 'Q', new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D } },
            { 'R', new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11 } },
            { 'S', new byte[] { 0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E } },
            { 'T', new byte[] { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 } },
            { 'U', new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E } },
            { 'V', new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 } },
            { 'W', new byte[] { 0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11 } },
            { 'X', new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 } },
            { 'Y', new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04 } },
            { 'Z', new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F } },
            { '0', new byte[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E } },
            { '1', new byte[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E } },
            { '2', new byte[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F } },
            { '3', new byte[] { 0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E } },
            { '4', new byte[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 } },
            { '5', new byte[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E } },
            { '6', new byte[] { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E } },
            { '7', new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 } },
            { '8', new byte[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E } },
            { '9', new byte[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C } },
            { '-', new byte[] { 0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00 } },
            { '.', new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C } },
            { ',', new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x04, 0x08 } },
            { ':', new byte[] { 0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00 } },
            { '/', new byte[] { 0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10 } },
            { '$', new byte[] { 0x04, 0x0F, 0x14, 0x0E, 0x05, 0x1E, 0x04 } },
            { '+', new byte[] { 0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00 } },
            { '(', new byte[] { 0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02 } },
            { ')', new byte[] { 0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08 } },
            { '[', new byte[] { 0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E } },
            { ']', new byte[] { 0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E } },
            { '!', new byte[] { 0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04 } },
            { '?', new byte[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04 } },
            { '>', new byte[] { 0x10, 0x08, 0x04, 0x02, 0x04, 0x08, 0x10 } },
            { '<', new byte[] { 0x02, 0x04, 0x08, 0x10, 0x08, 0x04, 0x02 } },
            { '|', new byte[] { 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 } },
            { '_', new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F } },
            { '*', new byte[] { 0x00, 0x0A, 0x04, 0x1F, 0x04, 0x0A, 0x00 } },
            { '=', new byte[] { 0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00 } },
            { '%', new byte[] { 0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03 } },
            { '\'', new byte[] { 0x04, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00 } },
            { '#', new byte[] { 0x0A, 0x1F, 0x0A, 0x0A, 0x1F, 0x0A, 0x00 } }
        };

        internal static Mesh GetOrCreateItinerarySheetMesh()
        {
            if (s_itinerarySheetMesh == null)
            {
                s_itinerarySheetMesh = CreateFlatCardMesh(0.21f, 0.005f, 0.28f, new Vector2(0.03f, 0.50f));
                s_itinerarySheetMesh.name = "AITraffic_ItinerarySheetMesh";
            }
            return s_itinerarySheetMesh;
        }

        internal static Mesh GetOrCreateConsoleScreenMesh()
        {
            if (s_consoleScreenMesh == null)
            {
                s_consoleScreenMesh = CreateFlatCardMesh(0.46f, 0.004f, 0.22f, new Vector2(0.01f, 0.01f));
                s_consoleScreenMesh.name = "AITraffic_ConsoleScreenMesh";
            }
            return s_consoleScreenMesh;
        }

        internal static Mesh GetOrCreateUnitCardMesh()
        {
            if (s_unitCardMesh == null)
            {
                s_unitCardMesh = CreateFlatCardMesh(1f, 1f, 1f, new Vector2(0.04f, 0.04f));
                s_unitCardMesh.name = "AITraffic_UnitCardMesh";
            }
            return s_unitCardMesh;
        }

        private static Mesh CreateFlatCardMesh(float width, float thickness, float depth, Vector2 backUv)
        {
            float hw = width * 0.5f;
            float hh = thickness * 0.5f;
            float hd = depth * 0.5f;

            Vector3[] vertices = new Vector3[24]
            {
                // Top face (+Y, printed face: +Z = top of page, +X = right)
                new Vector3(-hw,  hh, -hd),
                new Vector3(-hw,  hh,  hd),
                new Vector3( hw,  hh,  hd),
                new Vector3( hw,  hh, -hd),
                // Bottom face (-Y, paper backing)
                new Vector3(-hw, -hh, -hd),
                new Vector3(-hw, -hh,  hd),
                new Vector3( hw, -hh,  hd),
                new Vector3( hw, -hh, -hd),
                // Front edge (-Z)
                new Vector3(-hw, -hh, -hd),
                new Vector3(-hw,  hh, -hd),
                new Vector3( hw,  hh, -hd),
                new Vector3( hw, -hh, -hd),
                // Back edge (+Z)
                new Vector3( hw, -hh,  hd),
                new Vector3( hw,  hh,  hd),
                new Vector3(-hw,  hh,  hd),
                new Vector3(-hw, -hh,  hd),
                // Left edge (-X)
                new Vector3(-hw, -hh,  hd),
                new Vector3(-hw,  hh,  hd),
                new Vector3(-hw,  hh, -hd),
                new Vector3(-hw, -hh, -hd),
                // Right edge (+X)
                new Vector3( hw, -hh, -hd),
                new Vector3( hw,  hh, -hd),
                new Vector3( hw,  hh,  hd),
                new Vector3( hw, -hh,  hd)
            };

            Vector3[] normals = new Vector3[24]
            {
                Vector3.up, Vector3.up, Vector3.up, Vector3.up,
                Vector3.down, Vector3.down, Vector3.down, Vector3.down,
                Vector3.back, Vector3.back, Vector3.back, Vector3.back,
                Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward,
                Vector3.left, Vector3.left, Vector3.left, Vector3.left,
                Vector3.right, Vector3.right, Vector3.right, Vector3.right
            };

            Vector2[] uvs = new Vector2[24]
            {
                new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f),
                backUv, backUv, backUv, backUv,
                backUv, backUv, backUv, backUv,
                backUv, backUv, backUv, backUv,
                backUv, backUv, backUv, backUv,
                backUv, backUv, backUv, backUv
            };

            int[] triangles = new int[36]
            {
                 0,  1,  2,  0,  2,  3,
                 4,  6,  5,  4,  7,  6,
                 8,  9, 10,  8, 10, 11,
                12, 13, 14, 12, 14, 15,
                16, 17, 18, 16, 18, 19,
                20, 21, 22, 20, 22, 23
            };

            Mesh mesh = new Mesh();
            mesh.vertices = vertices;
            mesh.normals = normals;
            mesh.uv = uvs;
            mesh.triangles = triangles;
            mesh.RecalculateBounds();
            return mesh;
        }

        // CRITICAL INVARIANT [WRK-15]: Read only visual mesh/icon/hand-pose metadata from Resources.Load("JobOverview")
        // without instantiating the prefab so vanilla JobOverview / JobOverviewUse never attach to AI paperwork.
        public static bool TryExtractJobOverviewTemplate(
            out Mesh paperMesh,
            out Vector3 meshLocalPos,
            out Quaternion meshLocalRot,
            out Vector3 meshLocalScale,
            out InventoryItemSpec templateSpec,
            out DV.CabControls.Spec.Item templateItemSpec)
        {
            if (!_templateChecked)
            {
                _templateChecked = true;
                try
                {
                    GameObject prefab = Resources.Load<GameObject>("JobOverview");
                    if (prefab != null)
                    {
                        _cachedItemSpec = prefab.GetComponent<InventoryItemSpec>();
                        _cachedSpecItem = prefab.GetComponent<DV.CabControls.Spec.Item>();

                        MeshFilter[] filters = prefab.GetComponentsInChildren<MeshFilter>(true);
                        float bestVolume = -1f;
                        for (int i = 0; i < filters.Length; i++)
                        {
                            MeshFilter mf = filters[i];
                            if (mf == null || mf.sharedMesh == null) continue;
                            Vector3 sz = mf.sharedMesh.bounds.size;
                            float area = sz.x * sz.z + sz.x * sz.y + sz.y * sz.z;
                            if (area > bestVolume)
                            {
                                bestVolume = area;
                                _cachedPaperMesh = mf.sharedMesh;
                                _cachedMeshLocalPos = prefab.transform.InverseTransformPoint(mf.transform.position);
                                _cachedMeshLocalRot = Quaternion.Inverse(prefab.transform.rotation) * mf.transform.rotation;
                                _cachedMeshLocalScale = mf.transform.lossyScale;
                            }
                        }

                        _hasTemplate = (_cachedPaperMesh != null || _cachedItemSpec != null || _cachedSpecItem != null);
                    }
                }
                catch (Exception ex)
                {
                    Main.LogWarning(string.Format("[WorkerPaperwork] Could not inspect JobOverview template: {0}", ex.Message));
                    _hasTemplate = false;
                }
            }

            paperMesh = _cachedPaperMesh;
            meshLocalPos = _cachedMeshLocalPos;
            meshLocalRot = _cachedMeshLocalRot;
            meshLocalScale = _cachedMeshLocalScale;
            templateSpec = _cachedItemSpec;
            templateItemSpec = _cachedSpecItem;
            return _hasTemplate;
        }

        public static Texture2D RenderItineraryTexture(WorkerItinerarySheetData data, ItinerarySheetStatus status)
        {
            const int w = 512;
            const int h = 640;
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            Color32 paperBg = new Color32(244, 238, 219, 255);
            Color32 borderDark = new Color32(45, 55, 72, 255);
            Color32 navyBar = new Color32(26, 43, 69, 255);
            Color32 goldAccent = new Color32(214, 158, 46, 255);
            Color32 inkDark = new Color32(28, 32, 38, 255);
            Color32 inkMuted = new Color32(82, 90, 102, 255);
            Color32 ruleLine = new Color32(198, 189, 168, 255);
            Color32 white = new Color32(248, 248, 248, 255);

            Color32[] pixels = new Color32[w * h];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = paperBg;

            DrawRectBorder(pixels, w, h, 8, 8, w - 16, h - 16, 3, borderDark);
            FillRect(pixels, w, h, 14, h - 88, w - 28, 72, navyBar);
            FillRect(pixels, w, h, 14, h - 94, w - 28, 6, goldAccent);

            DrawText(pixels, w, h, "AI WORKER ITINERARY", 26, h - 50, 3, white);
            string sheetCode = (data != null && !string.IsNullOrEmpty(data.SheetId)) ? ("#" + data.SheetId) : "#SHEET";
            DrawText(pixels, w, h, sheetCode, w - 150, h - 46, 2, goldAccent);

            int y = h - 122;
            string locoLine = data != null
                ? string.Format("LOCO: {0} ({1}C {2:F0}M {3:F0}T)",
                    Trunc(data.LocoId, 12), data.ConsistCarCount, data.ConsistLength, data.ConsistMass)
                : "LOCO: UNASSIGNED";
            DrawText(pixels, w, h, locoLine, 26, y, 2, inkDark);
            y -= 26;

            string originLine = data != null
                ? string.Format("FROM: {0} [{1}]", Trunc(data.OriginStationName, 14), Trunc(data.OriginTrackName, 14))
                : "FROM: UNKNOWN";
            DrawText(pixels, w, h, originLine, 26, y, 2, inkMuted);
            y -= 18;
            FillRect(pixels, w, h, 24, y, w - 48, 2, ruleLine);
            y -= 24;

            DrawText(pixels, w, h, "ORDERED STOPS:", 26, y, 2, navyBar);
            y -= 26;

            if (data != null && data.Legs != null)
            {
                int maxRows = Mathf.Min(data.Legs.Count, 6);
                for (int i = 0; i < maxRows; i++)
                {
                    ItineraryLegDraft leg = data.Legs[i];
                    if (leg == null) continue;
                    string yard = (leg.DestinationStation != null && leg.DestinationStation.stationInfo != null)
                        ? leg.DestinationStation.stationInfo.YardID
                        : "DST";
                    string trk = leg.IsAutoSelectedTrack || leg.DestinationTrack == null
                        ? "AUTO"
                        : Trunc(leg.DestinationTrack.name, 10);
                    string dwellStr = (i == data.Legs.Count - 1)
                        ? "END"
                        : (leg.DwellSeconds < 0f ? "HOLD" : string.Format("{0:F0}S", leg.DwellSeconds));
                    string cutStr = (i < data.Legs.Count - 1 && leg.SetOutCutCount > 0)
                        ? string.Format(" -{0}C", leg.SetOutCutCount)
                        : string.Empty;

                    string row = string.Format("{0}. {1} [{2}]{3} ({4})", i + 1, yard, trk, cutStr, dwellStr);
                    DrawText(pixels, w, h, Trunc(row, 34), 28, y, 2, inkDark);
                    y -= 24;

                    string distRow = string.Format("   {0:F1}KM  EST ${1:N0}", leg.EstimatedDistance / 1000f, leg.EstimatedFee);
                    DrawText(pixels, w, h, distRow, 28, y, 2, inkMuted);
                    y -= 26;
                }
            }

            FillRect(pixels, w, h, 24, 134, w - 48, 2, ruleLine);
            string turnaroundLine = (data != null && !string.IsNullOrEmpty(data.TurnaroundBadge))
                ? ("MANEUVER: " + data.TurnaroundBadge)
                : "MANEUVER: DIRECT PULL";
            DrawText(pixels, w, h, Trunc(turnaroundLine, 34), 26, 106, 2, navyBar);

            string feeLine = data != null
                ? string.Format("TOTAL: ${0:N0} ({1:F1}KM)", data.EstimatedTotalFee, data.EstimatedTotalDistance / 1000f)
                : "TOTAL: $0";
            DrawText(pixels, w, h, feeLine, 26, 78, 2, inkDark);

            Color32 stampBg;
            string stampText;
            switch (status)
            {
                case ItinerarySheetStatus.Active:
                    stampBg = new Color32(28, 128, 64, 255);
                    stampText = "ACTIVE HAUL - DISPATCHED";
                    break;
                case ItinerarySheetStatus.Completed:
                    stampBg = new Color32(34, 90, 165, 255);
                    stampText = "COMPLETED - HANDED OVER";
                    break;
                case ItinerarySheetStatus.Cancelled:
                    stampBg = new Color32(168, 42, 42, 255);
                    stampText = "CANCELLED - VOID";
                    break;
                default:
                    stampBg = new Color32(186, 114, 18, 255);
                    stampText = "DRAFT: DROP IN CAB OR RADIO";
                    break;
            }

            FillRect(pixels, w, h, 20, 22, w - 40, 42, stampBg);
            DrawText(pixels, w, h, stampText, 32, 36, 2, white);

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        public static void RenderConsoleScreen(Texture2D targetTex, ConsoleScreenSnapshot snap)
        {
            if (targetTex == null) return;
            const int w = 1024;
            const int h = 512;

            if (s_consolePixels == null || s_consolePixels.Length != w * h)
            {
                s_consolePixels = new Color32[w * h];
            }

            Color32 bg = new Color32(13, 23, 36, 255);          // #0D1724
            Color32 bezel = new Color32(42, 72, 107, 255);      // #2A486B
            Color32 headerBg = new Color32(19, 43, 71, 255);    // #132B47
            Color32 headerLine = new Color32(31, 162, 184, 255);// #1FA2B8
            Color32 stripBg = new Color32(21, 36, 56, 255);     // #152438
            Color32 rowAltA = new Color32(16, 29, 46, 255);     // #101D2E
            Color32 rowAltB = new Color32(19, 34, 54, 255);     // #132236
            Color32 rowSel = new Color32(27, 59, 90, 255);      // #1B3B5A
            Color32 inspectorBg = new Color32(24, 45, 70, 255); // #182D46
            Color32 white = new Color32(244, 248, 252, 255);
            Color32 cyan = new Color32(84, 224, 240, 255);
            Color32 steel = new Color32(178, 198, 218, 255);
            Color32 mutedSlate = new Color32(128, 148, 170, 255);
            Color32 brightTeal = new Color32(36, 178, 198, 255);
            Color32 gold = new Color32(245, 198, 66, 255);
            Color32 amber = new Color32(255, 186, 68, 255);
            Color32 coral = new Color32(255, 128, 128, 255);
            Color32 mint = new Color32(124, 250, 176, 255);

            Color32[] pixels = s_consolePixels;
            for (int i = 0; i < pixels.Length; i++) pixels[i] = bg;

            DrawRectBorder(pixels, w, h, 0, 0, w, h, 6, bezel);
            FillRect(pixels, w, h, 6, 456, w - 12, 50, headerBg);
            FillRect(pixels, w, h, 6, 452, w - 12, 4, headerLine);

            DrawText(pixels, w, h, "AI WORKER DISPATCH", 20, 470, 3, white, 12);
            string yardBadge = string.Format("[{0} OFFICE]", Trunc(string.IsNullOrEmpty(snap.StationYardId) ? "YARD" : snap.StationYardId, 8));
            DrawText(pixels, w, h, yardBadge, 368, 473, 2, cyan, 12);

            Color32 scopeBg = snap.ShowAllValley ? new Color32(18, 96, 112, 255) : new Color32(28, 44, 64, 255);
            Color32 scopeFg = snap.ShowAllValley ? white : mutedSlate;
            string scopeTxt = snap.ShowAllValley ? "[ALL VALLEY]" : "[LOCAL 600M]";
            FillRect(pixels, w, h, 834, 463, 172, 34, scopeBg);
            DrawRectBorder(pixels, w, h, 834, 463, 172, 34, 2, snap.ShowAllValley ? brightTeal : bezel);
            DrawText(pixels, w, h, scopeTxt, 848, 473, 2, scopeFg, 10);

            if (snap.IsStandby)
            {
                FillRect(pixels, w, h, 60, 110, w - 120, 290, stripBg);
                DrawRectBorder(pixels, w, h, 60, 110, w - 120, 290, 3, bezel);
                DrawCenteredText(pixels, w, h, "STATION OFFICE 3D DISPATCH TERMINAL", 0, w, 336, 2, cyan);
                string stLabel = string.Format("{0} [{1}]",
                    Trunc(string.IsNullOrEmpty(snap.StationName) ? "STATION" : snap.StationName, 26),
                    Trunc(string.IsNullOrEmpty(snap.StationYardId) ? "YARD" : snap.StationYardId, 8));
                DrawCenteredText(pixels, w, h, stLabel, 0, w, 282, 3, white);
                DrawCenteredText(pixels, w, h, "APPROACH OR CLICK ANY KEY TO LOAD LOCOS", 0, w, 214, 2, gold);
                DrawCenteredText(pixels, w, h, "FREE PRINT TO OUTPUT TRAY - PAY ON ACTIVATION", 0, w, 162, 2, steel);
            }
            else
            {
                // Loco & Consist strip (y = 392..446)
                FillRect(pixels, w, h, 14, 392, w - 28, 54, stripBg);
                DrawRectBorder(pixels, w, h, 14, 392, w - 28, 54, 1, bezel);
                bool noLoco = string.IsNullOrEmpty(snap.LocoHeader) || snap.LocoHeader.IndexOf("NONE", StringComparison.OrdinalIgnoreCase) >= 0;
                string locoStr = "LOCO: " + (string.IsNullOrEmpty(snap.LocoHeader) ? "NONE IN 600M - PRESS [ALL VALLEY]" : snap.LocoHeader);
                DrawText(pixels, w, h, Trunc(locoStr, 80), 24, 424, 2, noLoco ? coral : white, 20);
                string consistStr = string.IsNullOrEmpty(snap.ConsistSummary) ? "NO CONSIST SELECTED" : snap.ConsistSummary;
                DrawText(pixels, w, h, Trunc(consistStr, 80), 24, 400, 2, steel, 20);

                // Ordered Stops list (y = 186..384, up to 6 rows, 33px pitch)
                int rowCount = snap.Stops != null ? Mathf.Min(snap.Stops.Length, 6) : 0;
                for (int i = 0; i < 6; i++)
                {
                    int rowY = 354 - i * 33;
                    Color32 rowFill = (i % 2 == 0) ? rowAltA : rowAltB;
                    if (i < rowCount)
                    {
                        ConsoleStopRow r = snap.Stops[i];
                        if (r.IsSelected)
                        {
                            rowFill = rowSel;
                        }
                        FillRect(pixels, w, h, 14, rowY, w - 28, 30, rowFill);
                        if (r.IsSelected)
                        {
                            FillRect(pixels, w, h, 14, rowY, 8, 30, gold);
                        }

                        string cur = r.IsSelected ? ">" : " ";
                        string yard = Trunc(string.IsNullOrEmpty(r.YardId) ? "---" : r.YardId, 4);
                        string trk = Trunc(string.IsNullOrEmpty(r.TrackLabel) ? "AUTO" : r.TrackLabel, 11);
                        string cutStr = r.IsFinal ? "FINAL" : (r.SetOutCutCount > 0 ? string.Format("CUT:{0}C", r.SetOutCutCount) : "CUT:0C");
                        string dwellStr = r.IsFinal ? "END" : Trunc(string.IsNullOrEmpty(r.DwellLabel) ? "5S" : r.DwellLabel, 5);
                        string previewStr = r.HasPreview
                            ? string.Format("{0:F1}KM ${1:N0}", r.PreviewDistanceKm, r.PreviewFee)
                            : "---";

                        string line = string.Format("{0}{1}. {2,-4} [{3,-11}] {4,-7} {5,-5} {6}",
                            cur, r.Index, yard, trk, cutStr, dwellStr, previewStr);
                        DrawText(pixels, w, h, Trunc(line, 80), 28, rowY + 8, 2, r.IsSelected ? white : steel, 20);
                    }
                    else
                    {
                        FillRect(pixels, w, h, 14, rowY, w - 28, 30, rowFill);
                    }
                }

                // Active Stop inspector bar (y = 134..172)
                FillRect(pixels, w, h, 14, 134, w - 28, 38, inspectorBg);
                FillRect(pixels, w, h, 14, 134, 8, 38, headerLine);
                string activeDetail = string.IsNullOrEmpty(snap.ActiveStopDetail) ? "NO ACTIVE STOP SELECTED" : snap.ActiveStopDetail;
                DrawText(pixels, w, h, Trunc(activeDetail, 80), 28, 146, 2, cyan, 20);

                // Planner note strip (y = 98..128)
                FillRect(pixels, w, h, 14, 98, w - 28, 30, rowAltA);
                bool hasNote = !string.IsNullOrEmpty(snap.PlannerNote);
                string noteText = hasNote
                    ? snap.PlannerNote
                    : "AIM & CLICK KEYS BELOW | PRINTED SHEETS LAND ON ELEVATED OUTPUT TRAY";
                DrawText(pixels, w, h, Trunc(noteText, 81), 24, 106, 2, hasNote ? amber : mutedSlate, 20);

                // Status / Route / Wage footer banner (y = 16..90)
                if (snap.PreviewPending)
                {
                    string dots = snap.PendingDotFrame == 0 ? "." : (snap.PendingDotFrame == 1 ? ".." : "...");
                    FillRect(pixels, w, h, 14, 16, w - 28, 74, new Color32(90, 62, 8, 255));
                    DrawRectBorder(pixels, w, h, 14, 16, w - 28, 74, 2, gold);
                    DrawText(pixels, w, h, "CALCULATING ROUTES & TURNAROUND" + dots, 28, 42, 3, gold, 20);
                }
                else if (!string.IsNullOrEmpty(snap.PreviewError))
                {
                    FillRect(pixels, w, h, 14, 16, w - 28, 74, new Color32(94, 25, 25, 255));
                    DrawRectBorder(pixels, w, h, 14, 16, w - 28, 74, 2, coral);
                    string errFull = "CANNOT PRINT: " + snap.PreviewError;
                    if (errFull.Length <= 78)
                    {
                        DrawText(pixels, w, h, errFull, 28, 46, 2, white, 20);
                    }
                    else
                    {
                        DrawText(pixels, w, h, errFull.Substring(0, 78), 28, 58, 2, white, 20);
                        DrawText(pixels, w, h, Trunc(errFull.Substring(78), 78), 28, 30, 2, coral, 20);
                    }
                }
                else if (snap.PreviewReady)
                {
                    FillRect(pixels, w, h, 14, 16, w - 28, 74, new Color32(15, 76, 46, 255));
                    DrawRectBorder(pixels, w, h, 14, 16, w - 28, 74, 2, mint);
                    string leg1Maneuver = string.IsNullOrEmpty(snap.TurnaroundBadge) ? "DIRECT PULL" : snap.TurnaroundBadge;
                    string line1 = string.Format("READY: {0:F1}KM | LEG 1: {1} | PRESS [PRINT]", snap.TotalDistanceKm, leg1Maneuver);
                    string lowFunds = snap.WalletMoney < snap.TotalFee ? " (LOW FUNDS)" : string.Empty;
                    string line2 = string.Format("ACTIVATION WAGE: ${0:N0} | WALLET: ${1:N0}{2}", snap.TotalFee, snap.WalletMoney, lowFunds);
                    DrawText(pixels, w, h, Trunc(line1, 79), 28, 58, 2, white, 20);
                    DrawText(pixels, w, h, Trunc(line2, 79), 28, 30, 2, snap.WalletMoney < snap.TotalFee ? amber : mint, 20);
                }
                else
                {
                    FillRect(pixels, w, h, 14, 16, w - 28, 74, new Color32(28, 42, 58, 255));
                    DrawRectBorder(pixels, w, h, 14, 16, w - 28, 74, 2, bezel);
                    DrawText(pixels, w, h, "SELECT LOCOMOTIVE & STOPS TO COMPUTE ROUTE", 28, 46, 2, steel, 20);
                }
            }

            targetTex.SetPixels32(pixels);
            targetTex.Apply(false, false);
        }

        public static Texture2D RenderButtonCapTexture(string line1, string line2, Color32 bgColor, Color32 borderColor, Color32 textColor)
        {
            const int w = 128;
            const int h = 64;
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            Color32[] pixels = new Color32[w * h];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = bgColor;
            DrawRectBorder(pixels, w, h, 0, 0, w, h, 4, borderColor);

            string l1 = string.IsNullOrEmpty(line1) ? string.Empty : line1.ToUpperInvariant();
            string l2 = string.IsNullOrEmpty(line2) ? string.Empty : line2.ToUpperInvariant();

            if (string.IsNullOrEmpty(l2))
            {
                int scale = l1.Length <= 8 ? 2 : 1;
                int textH = 7 * scale;
                int y = (h - textH) / 2;
                DrawCenteredText(pixels, w, h, l1, 4, w - 4, y, scale, textColor);
            }
            else
            {
                int maxLen = Mathf.Max(l1.Length, l2.Length);
                int scale = maxLen <= 8 ? 2 : 1;
                int lineH = 7 * scale;
                int gap = scale == 2 ? 6 : 8;
                int totalH = lineH * 2 + gap;
                int bottomY = (h - totalH) / 2;
                int topY = bottomY + lineH + gap;
                DrawCenteredText(pixels, w, h, l1, 4, w - 4, topY, scale, textColor);
                DrawCenteredText(pixels, w, h, l2, 4, w - 4, bottomY, scale, textColor);
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        public static Texture2D RenderTrayLabelTexture(string text)
        {
            const int w = 256;
            const int h = 48;
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            Color32 bg = new Color32(22, 27, 34, 255);
            Color32 brass = new Color32(198, 156, 62, 255);
            Color32 white = new Color32(246, 246, 246, 255);

            Color32[] pixels = new Color32[w * h];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = bg;
            DrawRectBorder(pixels, w, h, 0, 0, w, h, 3, brass);

            string label = string.IsNullOrEmpty(text) ? "OUTPUT TRAY" : text.ToUpperInvariant();
            int scale = label.Length <= 18 ? 2 : 1;
            int y = (h - 7 * scale) / 2;
            DrawCenteredText(pixels, w, h, label, 4, w - 4, y, scale, white);

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        private static void DrawCenteredText(Color32[] pixels, int texW, int texH, string text, int xMin, int xMax, int startY, int scale, Color32 col)
        {
            if (string.IsNullOrEmpty(text)) return;
            int advance = 6 * scale;
            int textWidth = text.Length * advance - scale;
            int startX = Mathf.Max(xMin, xMin + ((xMax - xMin) - textWidth) / 2);
            int rightMargin = Mathf.Max(4, texW - xMax);
            DrawText(pixels, texW, texH, text, startX, startY, scale, col, rightMargin);
        }

        private static string Trunc(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string upper = text.ToUpperInvariant();
            return upper.Length <= maxLen ? upper : upper.Substring(0, maxLen);
        }

        private static void FillRect(Color32[] pixels, int texW, int texH, int x, int y, int width, int height, Color32 col)
        {
            int x0 = Mathf.Clamp(x, 0, texW);
            int y0 = Mathf.Clamp(y, 0, texH);
            int x1 = Mathf.Clamp(x + width, 0, texW);
            int y1 = Mathf.Clamp(y + height, 0, texH);
            for (int py = y0; py < y1; py++)
            {
                int row = py * texW;
                for (int px = x0; px < x1; px++)
                {
                    pixels[row + px] = col;
                }
            }
        }

        private static void DrawRectBorder(Color32[] pixels, int texW, int texH, int x, int y, int width, int height, int thickness, Color32 col)
        {
            FillRect(pixels, texW, texH, x, y, width, thickness, col);
            FillRect(pixels, texW, texH, x, y + height - thickness, width, thickness, col);
            FillRect(pixels, texW, texH, x, y, thickness, height, col);
            FillRect(pixels, texW, texH, x + width - thickness, y, thickness, height, col);
        }

        private static void DrawText(Color32[] pixels, int texW, int texH, string text, int startX, int startY, int scale, Color32 col, int rightMargin = 12)
        {
            if (string.IsNullOrEmpty(text)) return;
            string upper = text.ToUpperInvariant();
            int cursorX = startX;
            int advance = 6 * scale;
            for (int i = 0; i < upper.Length; i++)
            {
                if (cursorX + 5 * scale > texW - rightMargin) break;
                char c = upper[i];
                byte[] rows;
                if (!Glyphs.TryGetValue(c, out rows))
                {
                    rows = Glyphs[' '];
                }
                for (int r = 0; r < 7; r++)
                {
                    byte bits = rows[r];
                    int pyBase = startY + (6 - r) * scale;
                    for (int colBit = 0; colBit < 5; colBit++)
                    {
                        if ((bits & (1 << (4 - colBit))) == 0) continue;
                        int pxBase = cursorX + colBit * scale;
                        FillRect(pixels, texW, texH, pxBase, pyBase, scale, scale, col);
                    }
                }
                cursorX += advance;
            }
        }
    }

    /// <summary>
    /// Physical, pocketable AI Worker Itinerary Sheet.
    /// Free to print at station offices; charges upfront fee upon cab drop/use or Comms Radio activation.
    /// </summary>
    // CRITICAL INVARIANT [WRK-15]: Exclude itinerary sheets from vanilla storage serialization across all StorageTypes
    // and never attach JobOverview/JobOverviewUse components so career saves and JobValidators remain untouched.
    public class WorkerItinerarySheet : MonoBehaviour
    {
        private static readonly List<WorkerItinerarySheet> s_allSheets = new List<WorkerItinerarySheet>();

        public WorkerItinerarySheetData Data { get; private set; }
        public ItinerarySheetStatus Status { get; private set; }
        public AtoBHaulTask LinkedTask { get; private set; }
        public bool IsPinnedInCab { get; private set; }

        private ItemBase _itemBase;
        private InventoryItemSpec _invSpec;
        private Rigidbody _rigidbody;
        private BoxCollider _boxCollider;
        private GameObject _visualGo;
        private MeshRenderer _paperRenderer;
        private Material _paperMaterial;
        private Texture2D _paperTexture;
        private bool _eventsHooked;
        private bool _pendingCabSettle;
        private bool _pendingRepinSettle;
        private float _cabSettleTimer;
        private float _activationCooldown;

        public bool IsGrabbedByPlayer
        {
            get { return _itemBase != null && _itemBase.IsGrabbed(); }
        }

        public static List<WorkerItinerarySheet> GetAllSheetsSnapshot()
        {
            for (int i = s_allSheets.Count - 1; i >= 0; i--)
            {
                if (s_allSheets[i] == null) s_allSheets.RemoveAt(i);
            }
            return new List<WorkerItinerarySheet>(s_allSheets);
        }

        public static WorkerItinerarySheet FindDraftSheetForLocomotive(TrainCar loco)
        {
            if (loco == null) return null;
            for (int i = s_allSheets.Count - 1; i >= 0; i--)
            {
                WorkerItinerarySheet s = s_allSheets[i];
                if (s == null)
                {
                    s_allSheets.RemoveAt(i);
                    continue;
                }
                if (s.Status == ItinerarySheetStatus.Draft && s.Data != null && s.Data.LeadLocomotive == loco)
                {
                    return s;
                }
            }
            return null;
        }

        public static WorkerItinerarySheet FindHeldOrPocketDraftSheet(TrainCar optionalLoco = null)
        {
            // 1. Check physically grabbed sheets first
            for (int i = s_allSheets.Count - 1; i >= 0; i--)
            {
                WorkerItinerarySheet s = s_allSheets[i];
                if (s == null)
                {
                    s_allSheets.RemoveAt(i);
                    continue;
                }
                if (s.Status == ItinerarySheetStatus.Draft && s.IsGrabbedByPlayer
                    && (optionalLoco == null || (s.Data != null && s.Data.LeadLocomotive == optionalLoco)))
                {
                    return s;
                }
            }

            // 2. Check inventory/hotbar pockets
            if (Inventory.Instance != null)
            {
                try
                {
                    GameObject[] items = Inventory.Instance.GetItemsArray(false);
                    if (items != null)
                    {
                        for (int i = 0; i < items.Length; i++)
                        {
                            if (items[i] == null) continue;
                            WorkerItinerarySheet s = items[i].GetComponent<WorkerItinerarySheet>();
                            if (s != null && s.Status == ItinerarySheetStatus.Draft
                                && (optionalLoco == null || (s.Data != null && s.Data.LeadLocomotive == optionalLoco)))
                            {
                                return s;
                            }
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        public static void NotifyTaskFinished(AtoBHaulTask task, bool completed)
        {
            if (task == null) return;
            for (int i = s_allSheets.Count - 1; i >= 0; i--)
            {
                WorkerItinerarySheet s = s_allSheets[i];
                if (s == null)
                {
                    s_allSheets.RemoveAt(i);
                    continue;
                }
                if (s.LinkedTask == task && s.Status == ItinerarySheetStatus.Active)
                {
                    s.MarkFinished(completed);
                }
            }
        }

        // CRITICAL INVARIANT [WRK-15]: Purge all mod-spawned itinerary sheets from Inventory and world on scene unload or mod disable.
        public static void ClearAllForWorldUnload()
        {
            List<WorkerItinerarySheet> snapshot = new List<WorkerItinerarySheet>(s_allSheets);
            s_allSheets.Clear();
            for (int i = 0; i < snapshot.Count; i++)
            {
                WorkerItinerarySheet s = snapshot[i];
                if (s == null || s.gameObject == null) continue;
                try
                {
                    if (Inventory.Instance != null)
                    {
                        Inventory.Instance.PurgeFromInventory(s.gameObject);
                    }
                }
                catch { }
                Destroy(s.gameObject);
            }
        }

        public static WorkerItinerarySheet Spawn(WorkerItinerarySheetData data, Vector3 worldPos, Quaternion worldRot, bool putInPocket = false)
        {
            if (data == null) return null;

            int worldItemLayer = LayerMask.NameToLayer("World_Item");
            if (worldItemLayer < 0) worldItemLayer = 27;

            GameObject go = new GameObject("WorkerItinerarySheet_" + (data.SheetId ?? "Draft"));
            go.SetActive(false);
            go.layer = worldItemLayer;

            Transform originParent = WorldMover.OriginShiftParent;
            if (originParent != null)
            {
                go.transform.SetParent(originParent, false);
            }
            go.transform.position = worldPos;
            go.transform.rotation = worldRot;

            Mesh templateMesh;
            Vector3 meshLocalPos;
            Quaternion meshLocalRot;
            Vector3 meshLocalScale;
            InventoryItemSpec templateInvSpec;
            DV.CabControls.Spec.Item templateItemSpec;
            DispatchPaperRenderer.TryExtractJobOverviewTemplate(
                out templateMesh, out meshLocalPos, out meshLocalRot, out meshLocalScale,
                out templateInvSpec, out templateItemSpec);

            // Clean procedural upright flat paper visual (0.21m x 0.005m x 0.28m, +Y face UV (0..1), +Z = top of page)
            GameObject visualGo = new GameObject("SheetPaperVisual");
            visualGo.layer = worldItemLayer;
            visualGo.transform.SetParent(go.transform, false);
            visualGo.transform.localPosition = Vector3.zero;
            visualGo.transform.localRotation = Quaternion.identity;
            visualGo.transform.localScale = Vector3.one;
            MeshFilter mf = visualGo.AddComponent<MeshFilter>();
            mf.sharedMesh = DispatchPaperRenderer.GetOrCreateItinerarySheetMesh();
            MeshRenderer paperRenderer = visualGo.AddComponent<MeshRenderer>();

            BoxCollider boxCol = go.AddComponent<BoxCollider>();
            boxCol.center = new Vector3(0f, 0.006f, 0f);
            boxCol.size = new Vector3(0.22f, 0.017f, 0.29f);
            boxCol.isTrigger = false;

            CustomNonVrGrabAnchor grabAnchor = go.AddComponent<CustomNonVrGrabAnchor>();
            grabAnchor.customLocalPosition = new Vector3(0f, -0.02f, 0f);
            grabAnchor.customLocalRotation = new Vector3(-75f, 0f, 0f);

            InventoryItemSpec invSpec = go.AddComponent<InventoryItemSpec>();
            if (templateInvSpec != null)
            {
                invSpec.PreviewPrefab = templateInvSpec.PreviewPrefab;
                invSpec.PreviewBounds = templateInvSpec.PreviewBounds;
                invSpec.ItemIconSpriteSimple = templateInvSpec.ItemIconSpriteSimple;
                invSpec.ItemIconSprite = templateInvSpec.ItemIconSprite;
                invSpec.ItemIconSpriteDropped = templateInvSpec.ItemIconSpriteDropped;
            }
            invSpec.BelongsToPlayer = true;
            invSpec.ImmuneToDumpster = false;
            invSpec.IsEssential = false;
            invSpec.NameOverride = string.Format("AI Itinerary ({0})", !string.IsNullOrEmpty(data.LocoId) ? data.LocoId : "Draft");

            // CRITICAL INVARIANT [WRK-15]: Exclude sheet from ALL vanilla StorageBase serialization so saves never reference runtime GOs.
            DV.CabControls.Spec.Item itemSpec = go.AddComponent<DV.CabControls.Spec.Item>();
            itemSpec.colliderGameObjects = new GameObject[] { go };
            itemSpec.itemType = global::ItemType.Paper;
            itemSpec.itemUseApproach = DV.CabControls.Spec.ItemUseApproach.OneShot;
            itemSpec.excludeFromStorageSerialization =
                StorageType.Inventory |
                StorageType.LostAndFound |
                StorageType.World |
                StorageType.InstalledGadgets |
                StorageType.ItemContainers;
            itemSpec.resetLayersOnAwake = true;
            itemSpec.respawnOnDropThroughFloor = true;
            itemSpec.receiveForces = false;
            itemSpec.rigidbodyMass = 0.25f;
            itemSpec.rigidbodyDrag = 1.0f;
            itemSpec.rigidbodyAngularDrag = 2.0f;
            if (templateItemSpec != null)
            {
                itemSpec.handPosesOverride = templateItemSpec.handPosesOverride;
                itemSpec.collision = templateItemSpec.collision;
                itemSpec.itemCollisionSoundCategory = templateItemSpec.itemCollisionSoundCategory;
            }

            WorkerItinerarySheet sheet = go.AddComponent<WorkerItinerarySheet>();
            sheet.Initialize(data, paperRenderer, invSpec, visualGo, boxCol);

            go.SetActive(true);
            sheet.BindItemBase();
            if (sheet._rigidbody != null && !sheet._rigidbody.isKinematic)
            {
                sheet._rigidbody.velocity = Vector3.zero;
                sheet._rigidbody.angularVelocity = Vector3.zero;
            }

            if (putInPocket && Inventory.Instance != null)
            {
                try
                {
                    if (Inventory.Instance.CanAddItem(go))
                    {
                        Inventory.Instance.AddItemToInventory(go, false);
                    }
                }
                catch (Exception ex)
                {
                    Main.LogWarning(string.Format("[WorkerPaperwork] Failed to place sheet into inventory: {0}", ex.Message));
                }
            }

            return sheet;
        }

        private void Awake()
        {
            if (!s_allSheets.Contains(this))
            {
                s_allSheets.Add(this);
            }
        }

        private void OnEnable()
        {
            BindItemBase();
            EnsureGrabbableState();
        }

        private void Start()
        {
            BindItemBase();
        }

        private void Initialize(WorkerItinerarySheetData data, MeshRenderer paperRenderer, InventoryItemSpec invSpec, GameObject visualGo, BoxCollider boxCollider)
        {
            Data = data;
            Status = ItinerarySheetStatus.Draft;
            _paperRenderer = paperRenderer;
            _invSpec = invSpec;
            _visualGo = visualGo;
            _boxCollider = boxCollider;
            RefreshVisualTexture();
        }

        private void BindItemBase()
        {
            if (_rigidbody == null)
            {
                _rigidbody = GetComponent<Rigidbody>();
            }
            if (_boxCollider == null)
            {
                _boxCollider = GetComponent<BoxCollider>();
            }
            if (_itemBase == null)
            {
                _itemBase = GetComponent<ItemBase>();
            }
            if (_itemBase != null && !_eventsHooked)
            {
                _eventsHooked = true;
                _itemBase.Grabbed += OnItemGrabbed;
                _itemBase.Ungrabbed += OnItemUngrabbed;
                _itemBase.Used += OnItemUsed;
            }
            EnsureGrabbableState();
        }

        private void EnsureGrabbableState()
        {
            if (IsGrabbedByPlayer) return;

            int worldItemLayer = LayerMask.NameToLayer("World_Item");
            if (worldItemLayer < 0) worldItemLayer = 27;

            if (gameObject.layer != worldItemLayer)
            {
                gameObject.layer = worldItemLayer;
            }
            if (_visualGo != null && _visualGo.layer != worldItemLayer)
            {
                _visualGo.layer = worldItemLayer;
            }
            if (_boxCollider == null)
            {
                _boxCollider = GetComponent<BoxCollider>();
            }
            if (_boxCollider != null)
            {
                _boxCollider.enabled = true;
                _boxCollider.isTrigger = false;
            }
            if (_itemBase != null)
            {
                try
                {
                    _itemBase.InteractionAllowed = true;
                    _itemBase.RefreshLayersExternal();
                }
                catch { }
            }
            var grabHandler = GetComponent<GrabHandlerItem>();
            if (grabHandler != null)
            {
                grabHandler.interactionAllowed = true;
            }
        }

        private void RefreshVisualTexture()
        {
            if (_paperRenderer == null) return;

            Texture2D nextTex = DispatchPaperRenderer.RenderItineraryTexture(Data, Status);
            if (_paperMaterial == null)
            {
                Shader shader = Shader.Find("Standard") ?? Shader.Find("Legacy Shaders/Diffuse");
                _paperMaterial = new Material(shader);
                _paperMaterial.color = Color.white;
                if (_paperMaterial.HasProperty("_Glossiness")) _paperMaterial.SetFloat("_Glossiness", 0.08f);
                if (_paperMaterial.HasProperty("_Metallic")) _paperMaterial.SetFloat("_Metallic", 0f);
                _paperRenderer.material = _paperMaterial;
            }

            if (_paperTexture != null)
            {
                Destroy(_paperTexture);
            }
            _paperTexture = nextTex;
            _paperMaterial.mainTexture = _paperTexture;
        }

        private void OnItemGrabbed(ControlImplBase ctrl)
        {
            _pendingCabSettle = false;
            _pendingRepinSettle = false;
            _cabSettleTimer = 0f;
            UnpinFromCab();
        }

        private void OnItemUngrabbed(ControlImplBase ctrl)
        {
            if (!IsInsideAssignedCab()) return;

            if (Status == ItinerarySheetStatus.Draft)
            {
                _pendingCabSettle = true;
                _cabSettleTimer = 0f;
            }
            else if (Status == ItinerarySheetStatus.Active)
            {
                _pendingRepinSettle = true;
                _cabSettleTimer = 0f;
            }
        }

        private void OnItemUsed()
        {
            if (Status != ItinerarySheetStatus.Draft || Data == null) return;
            if (!IsGrabbedByPlayer) return;

            if (Data.LeadLocomotive == null)
            {
                if (WorkerManager.Instance != null)
                {
                    WorkerManager.Instance.ShowToast("Itinerary sheet's locomotive no longer exists.", "[AI Worker Paperwork]", 6f, playWarningSound: true);
                }
                return;
            }

            if (PlayerManager.Car == Data.LeadLocomotive || IsInsideAssignedCab())
            {
                TryActivateFromCab(pinOnDash: false);
            }
            else if (WorkerManager.Instance != null)
            {
                WorkerManager.Instance.ShowToast(
                    string.Format("Board locomotive {0} cab (or use Comms Radio [AI WORKER]) to activate this sheet.", Data.LocoId),
                    "[AI Worker Paperwork]", 5f);
            }
        }

        private void Update()
        {
            if (_activationCooldown > 0f)
            {
                _activationCooldown -= Time.deltaTime;
            }

            if (!_pendingCabSettle && !_pendingRepinSettle) return;

            _cabSettleTimer += Time.deltaTime;
            bool settled = (_cabSettleTimer >= 0.40f)
                && (_rigidbody == null || _rigidbody.velocity.sqrMagnitude < 0.02f || _cabSettleTimer >= 1.40f);
            if (!settled) return;

            if (_pendingCabSettle)
            {
                _pendingCabSettle = false;
                if (!IsGrabbedByPlayer && Status == ItinerarySheetStatus.Draft && IsInsideAssignedCab())
                {
                    TryActivateFromCab(pinOnDash: true);
                }
            }
            else if (_pendingRepinSettle)
            {
                _pendingRepinSettle = false;
                if (!IsGrabbedByPlayer && Status == ItinerarySheetStatus.Active && IsInsideAssignedCab())
                {
                    PinToCabSurface();
                }
            }
        }

        private bool TryActivateFromCab(bool pinOnDash)
        {
            if (_activationCooldown > 0f || Status != ItinerarySheetStatus.Draft || WorkerManager.Instance == null)
            {
                return false;
            }
            _activationCooldown = 1.0f;

            string msg;
            if (WorkerManager.Instance.ActivateItinerarySheet(this, out msg))
            {
                if (pinOnDash && !IsGrabbedByPlayer)
                {
                    PinToCabSurface();
                }
                return true;
            }

            if (WorkerManager.Instance != null && !string.IsNullOrEmpty(msg))
            {
                WorkerManager.Instance.ShowToast("Sheet dispatch failed: " + msg, "[AI Worker Alert]", 8f, playWarningSound: true);
            }
            return false;
        }

        public void MarkActivated(AtoBHaulTask task)
        {
            LinkedTask = task;
            Status = ItinerarySheetStatus.Active;
            _pendingCabSettle = false;
            if (_invSpec != null) _invSpec.ImmuneToDumpster = true;
            RefreshVisualTexture();
        }

        public void MarkFinished(bool completed)
        {
            Status = completed ? ItinerarySheetStatus.Completed : ItinerarySheetStatus.Cancelled;
            _pendingCabSettle = false;
            _pendingRepinSettle = false;
            if (_invSpec != null) _invSpec.ImmuneToDumpster = false;
            UnpinFromCab();
            RefreshVisualTexture();
        }

        private bool IsInsideAssignedCab()
        {
            if (Data == null || Data.LeadLocomotive == null) return false;
            TrainCar loco = Data.LeadLocomotive;

            if (PlayerManager.Car == loco && (transform.position - loco.transform.position).sqrMagnitude <= 12f * 12f)
            {
                return true;
            }

            Vector3 local = loco.transform.InverseTransformPoint(transform.position);
            float halfLen = (loco.InterCouplerDistance > 0f ? loco.InterCouplerDistance : 16f) * 0.5f;
            return Mathf.Abs(local.x) <= 2.1f && local.y >= 0.4f && local.y <= 4.4f && Mathf.Abs(local.z) <= halfLen;
        }

        // CRITICAL INVARIANT [WRK-15]: Parent pinned cab sheets to loco.transform (NOT loco.interior, which unloads/destroys at distance)
        // so moving trains keep the sheet safely pinned on the dash/ledge without LOD loss or floating-origin drift.
        private void PinToCabSurface()
        {
            if (Data == null || Data.LeadLocomotive == null) return;
            TrainCar loco = Data.LeadLocomotive;
            SetReparentingEnabled(false);
            if (_rigidbody == null) _rigidbody = GetComponent<Rigidbody>();
            if (_rigidbody != null)
            {
                _rigidbody.velocity = Vector3.zero;
                _rigidbody.angularVelocity = Vector3.zero;
                _rigidbody.isKinematic = true;
            }
            transform.SetParent(loco.transform, true);
            IsPinnedInCab = true;
            EnsureGrabbableState();
        }

        private void UnpinFromCab()
        {
            if (!IsPinnedInCab) return;
            IsPinnedInCab = false;
            Transform originParent = WorldMover.OriginShiftParent;
            transform.SetParent(originParent, true);
            if (_rigidbody == null) _rigidbody = GetComponent<Rigidbody>();
            if (_rigidbody != null)
            {
                _rigidbody.isKinematic = false;
            }
            SetReparentingEnabled(true);
            EnsureGrabbableState();
        }

        private void SetReparentingEnabled(bool enabled)
        {
            MonoBehaviour[] behaviours = GetComponents<MonoBehaviour>();
            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour mb = behaviours[i];
                if (mb == null || mb == this) continue;
                string typeName = mb.GetType().Name;
                if (typeName.IndexOf("ItemReparenting", StringComparison.Ordinal) >= 0)
                {
                    mb.enabled = enabled;
                }
            }
        }

        private void OnTriggerEnter(Collider other)
        {
            if (other == null || Status == ItinerarySheetStatus.Active) return;

            bool isDumpster = other.GetComponentInParent<ItemDumpster>() != null
                || other.GetComponentInParent<JobAbandoner>() != null;
            if (!isDumpster) return;

            try
            {
                if (Inventory.Instance != null)
                {
                    Inventory.Instance.PurgeFromInventory(gameObject);
                }
            }
            catch { }

            if (WorkerManager.Instance != null)
            {
                WorkerManager.Instance.ShowToast("Itinerary sheet discarded.", "[AI Worker Paperwork]", 4f);
            }
            Destroy(gameObject);
        }

        private void OnDestroy()
        {
            s_allSheets.Remove(this);
            if (_itemBase != null && _eventsHooked)
            {
                _eventsHooked = false;
                _itemBase.Grabbed -= OnItemGrabbed;
                _itemBase.Ungrabbed -= OnItemUngrabbed;
                _itemBase.Used -= OnItemUsed;
            }
            if (_paperTexture != null)
            {
                Destroy(_paperTexture);
                _paperTexture = null;
            }
            if (_paperMaterial != null)
            {
                Destroy(_paperMaterial);
                _paperMaterial = null;
            }
        }
    }
}
