//2026-11-23 추가: uv.vpp를 대신하는 프로그램 내장 UV 검사 툴 선언부
// BatteryInspection의 ClsVisionHeader처럼 [디스플레이] 단위로 툴 클래스를 미리 선언해 두고,
// 세팅 창에서 작업자가 파라미터를 설정한다. 실행 순서는 uv.vpp와 같다.
//   전처리(R/G/B → B−R, B−G → MinMax → Median·Morphology) → 패턴 → 픽스처 → 원 찾기 → Blob(원 영역, C, L, R) → 판정
// (ColorMasking / Mask는 VPP에서 결과를 쓰지 않아 제외)
using Cognex.VisionPro;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;   //2026-11-24 추가: 모든 UV STEP에 설정 적용
using System.IO;

namespace FAVIS
{
    public static class UvVisionHeader
    {
        public const int MAX_DISPLAY_COUNT = 12;

        /// <summary>Blob 툴 개수. 0: 원 영역, 1: C, 2: L, 3: R</summary>
        public const int MAX_BLOB_COUNT = 4;
        public const int BLOB_RING = 0;
        public static readonly string[] ms_BlobName = { "원 영역", "C", "L", "R" };

        public const string SettingFolderName = "UvSetting";
        public const string SettingFileName = "UvSetting.json";
        public const string PatternFileName = "Pattern.vpp";

        /// <summary>디스플레이 = UV 시퀀스 하나 (STEP#n - UV)</summary>
        public static int mi_DisplayCount;
        public static string[] ms_SequenceName = new string[MAX_DISPLAY_COUNT];
        public static string[] ms_VppPath = new string[MAX_DISPLAY_COUNT];

        /// <summary>설정 파일이 있어 프로그램 툴로 검사하는 디스플레이인지. false면 기존 VPP로 검사한다.</summary>
        public static bool[] mb_UseSetting = new bool[MAX_DISPLAY_COUNT];

        //[디스플레이] 단위 툴 클래스
        public static ClsUvPreprocess[] moPreprocess = new ClsUvPreprocess[MAX_DISPLAY_COUNT];
        public static ClsUvPattern[] moPattern = new ClsUvPattern[MAX_DISPLAY_COUNT];
        //2026-11-23 추가: 하단 무늬 캘리퍼 원점 (실패하면 패턴으로 원점)
        public static ClsUvOrigin[] moOrigin = new ClsUvOrigin[MAX_DISPLAY_COUNT];
        public static ClsUvFixture[] moFixture = new ClsUvFixture[MAX_DISPLAY_COUNT];
        public static ClsUvCircle[] moCircle = new ClsUvCircle[MAX_DISPLAY_COUNT];
        public static ClsUvBlob[] moBlob = new ClsUvBlob[MAX_DISPLAY_COUNT];
        public static ClsUvJudge[] moJudge = new ClsUvJudge[MAX_DISPLAY_COUNT];

        /// <summary>자동 검사와 세팅 창이 같은 툴을 동시에 실행하지 않도록 잠근다.</summary>
        public static readonly object SyncRoot = new object();

        /// <summary>
        /// 시퀀스를 디스플레이로 등록하고 툴을 만든다. 설정 파일이 있으면 읽는다.
        /// 이미 등록된 시퀀스면 경로만 갱신하고 설정을 다시 읽는다.
        /// </summary>
        public static int Register(string sequenceName, string vppPath)
        {
            lock (SyncRoot)
            {
                int index = FindDisplay(sequenceName);
                if (index < 0)
                {
                    if (mi_DisplayCount >= MAX_DISPLAY_COUNT)
                    {
                        throw new InvalidOperationException(
                            $"UV 디스플레이는 최대 {MAX_DISPLAY_COUNT}개까지 등록할 수 있습니다.");
                    }

                    index = mi_DisplayCount++;
                    ms_SequenceName[index] = sequenceName;
                    InitializeDisplay(index);
                }

                ms_VppPath[index] = vppPath;
                mb_UseSetting[index] = false;
                if (HasSetting(index))
                {
                    LoadParameter(index);
                    mb_UseSetting[index] = true;
                }

                return index;
            }
        }

        public static int FindDisplay(string sequenceName)
        {
            for (int i = 0; i < mi_DisplayCount; i++)
            {
                if (string.Equals(ms_SequenceName[i], sequenceName, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        public static void InitializeDisplay(int iDisplay)
        {
            moPreprocess[iDisplay] = new ClsUvPreprocess();
            moPattern[iDisplay] = new ClsUvPattern();
            moOrigin[iDisplay] = new ClsUvOrigin();   //2026-11-23 추가
            moFixture[iDisplay] = new ClsUvFixture();
            moCircle[iDisplay] = new ClsUvCircle();
            moBlob[iDisplay] = new ClsUvBlob();
            moJudge[iDisplay] = new ClsUvJudge();

            moPreprocess[iDisplay].Initialize();
            moPattern[iDisplay].Initialize();
            moOrigin[iDisplay].Initialize();          //2026-11-23 추가
            moFixture[iDisplay].Initialize();
            moCircle[iDisplay].Initialize();
            moBlob[iDisplay].Initialize();
        }

        public static string GetSettingFolder(int iDisplay)
        {
            return Path.Combine(Path.GetDirectoryName(ms_VppPath[iDisplay]) ?? string.Empty, SettingFolderName);
        }

        public static bool HasSetting(int iDisplay)
        {
            return !string.IsNullOrWhiteSpace(ms_VppPath[iDisplay]) &&
                File.Exists(Path.Combine(GetSettingFolder(iDisplay), SettingFileName));
        }

        /// <summary>자동 검사에서 쓸 디스플레이 번호. 프로그램 툴을 쓰지 않으면 -1.</summary>
        public static int GetActiveDisplay(string sequenceName)
        {
            int index = FindDisplay(sequenceName);
            return index >= 0 && mb_UseSetting[index] && moJudge[index].mi_Use == 1 ? index : -1;
        }

        #region 저장 / 불러오기

        public static void SaveParameter(int iDisplay)
        {
            string folder = GetSettingFolder(iDisplay);
            Directory.CreateDirectory(folder);

            var root = new JObject
            {
                ["Preprocess"] = JObject.FromObject(moPreprocess[iDisplay]),
                ["Pattern"] = JObject.FromObject(moPattern[iDisplay]),
                ["Origin"] = JObject.FromObject(moOrigin[iDisplay]),   //2026-11-23 추가
                ["Fixture"] = JObject.FromObject(moFixture[iDisplay]),
                ["Circle"] = JObject.FromObject(moCircle[iDisplay]),
                ["Blob"] = JObject.FromObject(moBlob[iDisplay]),
                ["Judge"] = JObject.FromObject(moJudge[iDisplay])
            };
            File.WriteAllText(Path.Combine(folder, SettingFileName), root.ToString(Formatting.Indented));
            moPattern[iDisplay].SavePattern(Path.Combine(folder, PatternFileName));
            mb_UseSetting[iDisplay] = true;
        }

        public static void LoadParameter(int iDisplay)
        {
            string folder = GetSettingFolder(iDisplay);
            JObject root = JObject.Parse(File.ReadAllText(Path.Combine(folder, SettingFileName)));
            var settings = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };

            Populate(root["Preprocess"], moPreprocess[iDisplay], settings);
            Populate(root["Pattern"], moPattern[iDisplay], settings);
            Populate(root["Origin"], moOrigin[iDisplay], settings);    //2026-11-23 추가 (없으면 기본값: 사용)
            moOrigin[iDisplay].SetVariableToRegion();
            Populate(root["Fixture"], moFixture[iDisplay], settings);
            Populate(root["Circle"], moCircle[iDisplay], settings);
            Populate(root["Blob"], moBlob[iDisplay], settings);
            Populate(root["Judge"], moJudge[iDisplay], settings);

            moPattern[iDisplay].LoadPattern(Path.Combine(folder, PatternFileName));
            moBlob[iDisplay].ValidateParameter();
        }

        //2026-11-24 추가: 현재 디스플레이 설정을 저장하고, 다른 모든 UV 디스플레이(STEP)에 같은 설정 파일을 복사해 바로 다시 읽는다.
        //  복사: UvSetting.json(파라미터 · 기준 원점 · 원점 보정) + Pattern.vpp(학습 패턴). 기존 파일은 .bak으로 백업.
        //  반환: 적용한 시퀀스 이름 목록
        public static List<string> CopySettingToAll(int source)
        {
            lock (SyncRoot)
            {
                SaveParameter(source);
                string sourceFolder = GetSettingFolder(source);
                var applied = new List<string>();
                for (int i = 0; i < mi_DisplayCount; i++)
                {
                    if (i == source || string.IsNullOrWhiteSpace(ms_VppPath[i]))
                    {
                        continue;
                    }

                    string targetFolder = GetSettingFolder(i);
                    if (string.Equals(Path.GetFullPath(targetFolder), Path.GetFullPath(sourceFolder), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;   // 같은 VPP 폴더를 쓰는 시퀀스는 이미 같은 설정
                    }

                    Directory.CreateDirectory(targetFolder);
                    foreach (string name in new[] { SettingFileName, PatternFileName })
                    {
                        string from = Path.Combine(sourceFolder, name);
                        string to = Path.Combine(targetFolder, name);
                        if (!File.Exists(from))
                        {
                            continue;
                        }

                        if (File.Exists(to))
                        {
                            File.Copy(to, to + ".bak", true);
                        }

                        File.Copy(from, to, true);
                    }

                    LoadParameter(i);
                    mb_UseSetting[i] = true;
                    applied.Add(ms_SequenceName[i]);
                }

                return applied;
            }
        }

        private static void Populate(JToken token, object target, JsonSerializerSettings settings)
        {
            if (token != null)
            {
                JsonConvert.PopulateObject(token.ToString(), target, settings);
            }
        }

        #endregion
    }

    /// <summary>
    /// Cognex 열거형 값을 정수로 읽고 쓴다. VPP의 값을 그대로 옮기고,
    /// 세팅 창 콤보박스는 실제 DLL의 열거형 이름으로 채운다.
    /// </summary>
    public static class CogEnum
    {
        public static object GetObject(object target, string propertyName)
        {
            return target?.GetType().GetProperty(propertyName)?.GetValue(target);
        }

        public static Type GetEnumType(object target, string propertyName)
        {
            Type type = target?.GetType().GetProperty(propertyName)?.PropertyType;
            return type != null && type.IsEnum ? type : null;
        }

        public static int Get(object target, string propertyName, int fallback = 0)
        {
            try
            {
                object value = GetObject(target, propertyName);
                return value == null ? fallback : Convert.ToInt32(value);
            }
            catch
            {
                return fallback;
            }
        }

        public static void Set(object target, string propertyName, int value)
        {
            var property = target?.GetType().GetProperty(propertyName);
            if (property == null || !property.CanWrite || !property.PropertyType.IsEnum)
            {
                return;
            }

            property.SetValue(target, Enum.ToObject(property.PropertyType, value));
        }

        /// <summary>이름이 있으면 그 값을, 없으면 fallback을 돌려준다.</summary>
        public static int ValueOf(object target, string propertyName, string name, int fallback)
        {
            Type type = GetEnumType(target, propertyName);
            if (type == null || Array.IndexOf(Enum.GetNames(type), name) < 0)
            {
                return fallback;
            }

            return Convert.ToInt32(Enum.Parse(type, name));
        }
    }

    /// <summary>툴 실행 결과 확인 공통 함수</summary>
    internal static class UvToolRun
    {
        public static void Check(ICogTool tool, string name)
        {
            if (tool.RunStatus.Result == CogToolResultConstants.Error)
            {
                throw new InvalidOperationException($"{name} 실행 실패: {tool.RunStatus.Message}");
            }
        }
    }
}
