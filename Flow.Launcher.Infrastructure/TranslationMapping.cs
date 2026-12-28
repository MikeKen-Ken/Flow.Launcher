using System;
using System.Collections.Generic;

namespace Flow.Launcher.Infrastructure
{
    public class TranslationMapping
    {
        private bool _isConstructed;

        // Assuming one original item maps to multi translated items
        // list[i] is the last translated index + 1 of original index i
        private readonly List<int> _originalToTranslated = new();

        private ulong _pinyinInsertedSpacesMask;
        private HashSet<int> _extraPinyinInsertedSpaces;

        private ulong _chineseOriginalMask;
        private HashSet<int> _extraChineseOriginalIndices;

        public void AddNewIndex(int translatedIndex, int length)
        {
            if (_isConstructed)
                throw new InvalidOperationException("Mapping shouldn't be changed after construction");
            _originalToTranslated.Add(translatedIndex + length);
        }

        internal void MarkPinyinInsertedSpace(int translatedIndex)
        {
            if (_isConstructed)
                throw new InvalidOperationException("Mapping shouldn't be changed after construction");

            if ((uint)translatedIndex < 64)
            {
                _pinyinInsertedSpacesMask |= 1UL << translatedIndex;
            }
            else if (translatedIndex >= 64)
            {
                _extraPinyinInsertedSpaces ??= new HashSet<int>();
                _extraPinyinInsertedSpaces.Add(translatedIndex);
            }
        }

        internal bool IsPinyinInsertedSpace(int translatedIndex)
        {
            if ((uint)translatedIndex < 64)
                return (_pinyinInsertedSpacesMask & (1UL << translatedIndex)) != 0;

            return _extraPinyinInsertedSpaces != null && _extraPinyinInsertedSpaces.Contains(translatedIndex);
        }

        internal void MarkOriginalChar(int originalIndex, bool isChinese)
        {
            if (_isConstructed)
                throw new InvalidOperationException("Mapping shouldn't be changed after construction");

            if (!isChinese || originalIndex < 0)
                return;

            if ((uint)originalIndex < 64)
            {
                _chineseOriginalMask |= 1UL << originalIndex;
            }
            else
            {
                _extraChineseOriginalIndices ??= new HashSet<int>();
                _extraChineseOriginalIndices.Add(originalIndex);
            }
        }

        internal bool IsChineseAtOriginalIndex(int originalIndex)
        {
            if (originalIndex < 0)
                return false;

            if ((uint)originalIndex < 64)
                return (_chineseOriginalMask & (1UL << originalIndex)) != 0;

            return _extraChineseOriginalIndices != null && _extraChineseOriginalIndices.Contains(originalIndex);
        }

        public int MapToOriginalIndex(int translatedIndex)
        {
            var searchResult = _originalToTranslated.BinarySearch(translatedIndex);
            return searchResult >= 0 ? searchResult + 1 : ~searchResult;
        }

        public void EndConstruct()
        {
            if (_isConstructed)
                throw new InvalidOperationException("Mapping has already been constructed");
            _isConstructed = true;
        }
    }
}
