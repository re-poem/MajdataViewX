using MajdataViewX.Base;
using MajdataViewX.Types.Input;
using MajdataViewX.Types.Notes;
using Unity.Burst;
using Unity.Mathematics;
using static MajdataViewX.Managers.SkinManager;

namespace MajdataViewX.Notes.NoteDatas
{
    [BurstCompile]
    public struct TouchData
    {
        public float time;
        public SensorType sensor;
        public float hspeed;
        public readonly float speed => NoteHelper.Settings.TouchSpeed * hspeed;
        public int sensorOrderIndex;
        
        public int aboveIndex;

        public bool isHanabi;
        public bool isEach;
        public bool isEx;
        public bool isBreak;
        public bool isMine;
        public bool isIgnoreSV;

        public bool isFolded;

        public bool isAppearing;
        public bool isEnd;
        public float2 centerPos;

        public float wholeDuration;
        public float moveDuration;
        public float displayDuration;

        public float fanAlpha;

        public NoteSp fanSprite;
        public NoteSp pointSprite;
        public NoteSp justSprite;

        public bool isJudged;
        public JudgeGrade judgeGrade;
        public float diff;

        public int groupId;

        public void Init()
        {
            groupId = -1;
            fanAlpha = 0;

            centerPos = MajPos.GetAreaPos(sensor);

            wholeDuration = 3.209385682f * math.pow(math.abs(speed), -0.9549621752f);
            displayDuration = 0.2f * wholeDuration;
            moveDuration = 0.8f * wholeDuration;

            fanSprite = NoteSp.TOUCH;
            pointSprite = NoteSp.TOUCH_POINT;
            justSprite = NoteSp.TOUCH_JUST;

            if (isEach)
            {
                fanSprite = NoteSp.TOUCH_EACH;
                pointSprite = NoteSp.TOUCH_POINT_EACH;
            }
            if (isBreak)
            {
                fanSprite = NoteSp.TOUCH_BREAK;
                pointSprite = NoteSp.TOUCH_POINT_BREAK;
            }
            if (isMine)
            {
                if (isBreak)
                {
                    fanSprite = NoteSp.TOUCH_BREAK_MINE;
                    pointSprite = NoteSp.TOUCH_POINT_BREAK_MINE;
                }
                else
                {
                    fanSprite = NoteSp.TOUCH_MINE;
                    pointSprite = NoteSp.TOUCH_POINT_MINE;
                }
            }
        }

        public void Reset()
        {
            isAppearing = default;
            isEnd = default;

            fanAlpha = default;
            isJudged = default;
            judgeGrade = default;
            diff = default;
        }
    }
}
