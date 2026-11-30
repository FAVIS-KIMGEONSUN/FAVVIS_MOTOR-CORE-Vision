using System;

namespace FAVIS
{
    public sealed class TestPLC : PlcController
    {
        protected override bool InternalStart()
        {
            return true;
        }

        protected override void InternalStop()
        {

        }

        //2026-11-30 변경: Test 창에서 입력한 Model No를 그대로 쓴다 (원래는 항상 1로 덮어씀 → 미등록 모델 시험 불가)
        public override int ReadInput()
        {
            lock (_sync)
            {
                if (_input.ModelNo <= 0 && !App.IsSimulation)
                {
                    _input.ModelNo = 1;
                }

                return _input.ModelNo;
            }
        }

        public override bool WriteWord(string address, int value)
        {
            return true;
        }

        protected override void WriteOutputWord()
        {

        }

        public override void Dispose()
        {
            Stop();
        }
    }
}
