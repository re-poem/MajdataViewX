using ManagedBass;
using System;

namespace MajdataViewX.Types.Audio
{
    public class AudioSample : IDisposable
    {
        public SampleType SampleType { get; init; }
        
        private readonly int _handle;
        private int _mainChannel;

        private float _volume;
        
        public double Length { get; }
        public float BaseFrequency { get; }

        public double CurrentSec
        {
            get => Bass.ChannelBytes2Seconds(
                _mainChannel,
                Bass.ChannelGetPosition(_mainChannel));
            set => Bass.ChannelSetPosition(
                _mainChannel,
                Bass.ChannelSeconds2Bytes(_mainChannel, value));
        }

        public float Volume
        {
            get => _volume;
            set
            {
                _volume = Math.Clamp(value, 0f, 2f);

                if (_mainChannel != 0)
                    Bass.ChannelSetAttribute(
                        _mainChannel,
                        ChannelAttribute.Volume,
                        _volume);
            }
        }

        public float Speed
        {
            get =>
                (float)Bass.ChannelGetAttribute(
                    _mainChannel,
                    ChannelAttribute.Frequency) / BaseFrequency;

            set =>
                Bass.ChannelSetAttribute(
                    _mainChannel,
                    ChannelAttribute.Frequency,
                    BaseFrequency * value);
        }



        /// <param name="max">最大并发播放数（<see cref="PlayOneShot"/> 重叠触发用）。</param>
        public AudioSample(string file, int max = 1)
        {
            _handle = Bass.SampleLoad(file, 0, 0, max, BassFlags.SampleOverrideLongestPlaying);
            _mainChannel = Bass.SampleGetChannel(_handle);

            Length = Bass.ChannelBytes2Seconds(
                _mainChannel,
                Bass.ChannelGetLength(_mainChannel));
            BaseFrequency =
                (float)Bass.ChannelGetAttribute(
                    _mainChannel,
                    ChannelAttribute.Frequency);
        }

        /// <summary>
        /// 从当前位置继续播放（resume 语义，不重置位置）。
        /// </summary>
        public void Play()
        {
            Bass.ChannelPlay(_mainChannel, false);
        }

        public void Pause()
        {
            Bass.ChannelPause(_mainChannel);
        }

        public void Stop()
        {
            Bass.ChannelStop(_mainChannel);
        }

        /// <summary>
        /// 播放一次，此时main channel会被改为最新播放的那个channel
        /// 以供停止，也就是说max>1的情况只能停止最后一个
        /// </summary>
        public void PlayOneShot()
        {
            _mainChannel = Bass.SampleGetChannel(_handle);
            Bass.ChannelSetAttribute(
                _mainChannel,
                ChannelAttribute.Volume,
                _volume);
            Bass.ChannelPlay(_mainChannel, true);
        }

        public void Dispose()
        {
            Bass.SampleFree(_handle);
        }
    }
}