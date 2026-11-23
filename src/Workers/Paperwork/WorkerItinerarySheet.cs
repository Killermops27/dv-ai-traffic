using System;
using System.Collections.Generic;
using UnityEngine;
using DV.CabControls;
using DV.CabControls.Spec;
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

    /// <summary>
    /// Pure procedural pixel-bitmap renderer and read-only DV JobOverview template extractor
    /// for diegetic dispatch desk pads and physical itinerary sheets.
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
            { '=', new byte[] { 0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00 } },
            { '%', new byte[] { 0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03 } },
            { '\'', new byte[] { 0x04, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00 } },
            { '#', new byte[] { 0x0A, 0x1F, 0x0A, 0x0A, 0x1F, 0x0A, 0x00 } }
        };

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

        public static Texture2D RenderDeskPadTexture(string stationYardId, string stationName)
        {
            const int w = 512;
            const int h = 640;
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            Color32 paperBg = new Color32(246, 241, 226, 255);
            Color32 navyBar = new Color32(20, 48, 78, 255);
            Color32 tealAccent = new Color32(36, 148, 168, 255);
            Color32 inkDark = new Color32(28, 32, 38, 255);
            Color32 inkMuted = new Color32(82, 90, 102, 255);
            Color32 white = new Color32(248, 248, 248, 255);

            Color32[] pixels = new Color32[w * h];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = paperBg;

            DrawRectBorder(pixels, w, h, 10, 10, w - 20, h - 20, 4, navyBar);
            FillRect(pixels, w, h, 18, h - 110, w - 36, 86, navyBar);
            FillRect(pixels, w, h, 18, h - 118, w - 36, 8, tealAccent);

            DrawText(pixels, w, h, "AI WORKER DISPATCH", 32, h - 58, 3, white);
            DrawText(pixels, w, h, "STATION OFFICE TERMINAL", 32, h - 90, 2, tealAccent);

            string stLine = string.Format("OFFICE: {0} [{1}]", Trunc(stationName, 16), Trunc(stationYardId, 6));
            DrawText(pixels, w, h, stLine, 32, h - 160, 2, inkDark);

            DrawText(pixels, w, h, "MULTI-STOP ITINERARIES", 32, h - 220, 2, navyBar);
            DrawText(pixels, w, h, "- ORDERED WAYPOINT STOPS", 32, h - 255, 2, inkMuted);
            DrawText(pixels, w, h, "- INTERMEDIATE TAIL SET-OUTS", 32, h - 285, 2, inkMuted);
            DrawText(pixels, w, h, "- AUTO-FILL FROM COUPLED JOBS", 32, h - 315, 2, inkMuted);
            DrawText(pixels, w, h, "- RUN-AROUND & ROUTE PREVIEW", 32, h - 345, 2, inkMuted);

            FillRect(pixels, w, h, 28, 120, w - 56, 70, tealAccent);
            DrawText(pixels, w, h, "CLICK TO PLAN", 90, 162, 3, white);
            DrawText(pixels, w, h, "& PRINT SHEET", 96, 132, 3, white);

            DrawText(pixels, w, h, "FREE TO PRINT - PAY ON ACTIVATION", 34, 48, 2, inkMuted);

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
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

        private static void DrawText(Color32[] pixels, int texW, int texH, string text, int startX, int startY, int scale, Color32 col)
        {
            if (string.IsNullOrEmpty(text)) return;
            string upper = text.ToUpperInvariant();
            int cursorX = startX;
            int advance = 6 * scale;
            for (int i = 0; i < upper.Length; i++)
            {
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
                if (cursorX + advance >= texW - 12) break;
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

            GameObject go = new GameObject("WorkerItinerarySheet_" + (data.SheetId ?? "Draft"));
            go.SetActive(false);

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
            bool hasTemplate = DispatchPaperRenderer.TryExtractJobOverviewTemplate(
                out templateMesh, out meshLocalPos, out meshLocalRot, out meshLocalScale,
                out templateInvSpec, out templateItemSpec);

            // Visual paper surface
            GameObject visualGo;
            if (templateMesh != null)
            {
                visualGo = new GameObject("SheetPaperVisual");
                visualGo.transform.SetParent(go.transform, false);
                visualGo.transform.localPosition = meshLocalPos;
                visualGo.transform.localRotation = meshLocalRot;
                visualGo.transform.localScale = meshLocalScale;
                MeshFilter mf = visualGo.AddComponent<MeshFilter>();
                mf.sharedMesh = templateMesh;
                visualGo.AddComponent<MeshRenderer>();
            }
            else
            {
                visualGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
                visualGo.name = "SheetPaperVisual";
                visualGo.transform.SetParent(go.transform, false);
                visualGo.transform.localPosition = Vector3.zero;
                visualGo.transform.localRotation = Quaternion.identity;
                visualGo.transform.localScale = new Vector3(0.24f, 0.006f, 0.32f);
                Collider primCol = visualGo.GetComponent<Collider>();
                if (primCol != null) Destroy(primCol);
            }

            BoxCollider boxCol = go.AddComponent<BoxCollider>();
            boxCol.center = new Vector3(0f, 0.006f, 0f);
            boxCol.size = new Vector3(0.25f, 0.025f, 0.33f);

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
            sheet.Initialize(data, visualGo.GetComponent<MeshRenderer>(), invSpec);

            go.SetActive(true);
            sheet.BindItemBase();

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

        private void Start()
        {
            BindItemBase();
        }

        private void Initialize(WorkerItinerarySheetData data, MeshRenderer paperRenderer, InventoryItemSpec invSpec)
        {
            Data = data;
            Status = ItinerarySheetStatus.Draft;
            _paperRenderer = paperRenderer;
            _invSpec = invSpec;
            RefreshVisualTexture();
        }

        private void BindItemBase()
        {
            if (_rigidbody == null)
            {
                _rigidbody = GetComponent<Rigidbody>();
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
