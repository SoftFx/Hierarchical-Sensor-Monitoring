using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using HSMDatabase.AccessManager;
using HSMDatabase.LevelDB.Extensions;


namespace HSMDatabase.LevelDB.DatabaseImplementations
{
    internal sealed class SensorValuesDatabaseWorker : IntervalDataseBase, ISensorValuesDatabase
    {

        // rowDatabase: the open row database of the instance this one replaces in a live swap (#1804).
        public SensorValuesDatabaseWorker(string name, long from, long to, LevelDBDatabaseAdapter rowDatabase = null) : base(name, from, to, rowDatabase)
        {
        }


        public void FillLatestValues(Dictionary<byte[], (long, byte[], byte[])> keyValuePairs)
        {
            try
            {
                _openedDb.FillLatestValues(keyValuePairs, To);
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to fill sensors latest values");
            }
        }

        public void PutSensorValue(byte[] key, byte[] value)
        {
            try
            {
                OnBeforePut();
                _openedDb.Put(key, value);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to write data for {DbKey.Describe(key)}");
            }
        }

        // For writers whose next step depends on the write having happened
        // (the sensor-move merge deletes the source rows afterwards, #1720).
        public void PutSensorValueOrThrow(byte[] key, byte[] value)
        {
            OnBeforePut();
            _openedDb.Put(key, value);
        }

        public void RemoveSensorValues(byte[] from, byte[] to)
        {
            try
            {
                _openedDb.DeleteValueFromTo(from, to, OnBeforeDelete);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed removing values [{DbKey.Describe(from)}, {DbKey.Describe(to)}] - {e.Message}");
            }
        }

        public byte[] Get(byte[] key, byte[] sensorId)
        {
            try
            {
                return _openedDb.Get(key, sensorId);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting value {DbKey.Describe(key)} - {e.Message}");

                return [];
            }
        }

        public byte[] GetLatest(byte[] key, byte[] sensorId)
        {
            try
            {
                return _openedDb.GetLatest(key, sensorId);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting latest value {DbKey.Describe(key)} - {e.Message}");

                return null;
            }
        }

        public byte[] GetLatestOrThrow(byte[] key, byte[] sensorId) => _openedDb.GetLatest(key, sensorId);

        public byte[] GetFirst(byte[] key, byte[] sensorId)
        {
            try
            {
                return _openedDb.GetFirst(key, sensorId);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting first value {DbKey.Describe(key)} - {e.Message}");

                return null;
            }
        }

        public Dictionary<Guid, (byte[], byte[])> GetLastAndFirstValues(IEnumerable<Guid> sensorIds,Dictionary<Guid, (byte[] lastValue, byte[] firstValue)> results = null)
        {
            try
            {
                return _openedDb.GetLastAndFirstValues(sensorIds, results);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting latest values - {e.Message}");
                return new Dictionary<Guid, (byte[], byte[])>();
            }
        }

        public IEnumerable<byte[]> GetValuesFrom(byte[] from, byte[] to)
        {
            try
            {
                return _openedDb.GetValueFromTo(from, to);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting value [{DbKey.Describe(from)}, {DbKey.Describe(to)}] - {e.Message}");

                return Enumerable.Empty<byte[]>();
            }
        }

        public IEnumerable<byte[]> GetValuesTo(byte[] from, byte[] to)
        {
            try
            {
                return _openedDb.GetValueToFrom(from, to);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting value [{DbKey.Describe(to)}, {DbKey.Describe(from)}] - {e.Message}");

                return Enumerable.Empty<byte[]>();
            }
        }

        public IEnumerable<(byte[] key, byte[] value)> GetKeysValuesTo(byte[] from, byte[] to)
        {
            try
            {
                return _openedDb.GetValueKeyPairToFrom(from, to);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting value [{DbKey.Describe(to)}, {DbKey.Describe(from)}] - {e.Message}");

                return Enumerable.Empty<(byte[], byte[])>();
            }
        }

        // No fallback to "no values" here: the caller takes a read that fails for "cannot tell" (#1913).
        public IEnumerable<byte[]> GetValuesWithFirstByte(byte[] from, byte[] to, byte firstByte, System.Threading.CancellationToken token = default) =>
            _openedDb.GetValuesWithFirstByte(from, to, firstByte, token);

        public IEnumerable<(byte[] key, byte[] value)> GetAll()
        {
            try
            {
                return _openedDb.GetAll();
            }
            catch (Exception e)
            {
                _logger.Error($"Failed getting all values - {e.Message}");

                return [];
            }
        }

        // The loop DatabaseCore.CalculateSensorHistorySize ran over GetKeysValuesTo before #1803.
        public (long count, long keyBytes, long valueBytes) CalculateHistorySize(byte[] from, byte[] to)
        {
            long count = 0, keyBytes = 0, valueBytes = 0;

            foreach (var (key, value) in _openedDb.GetValueKeyPairToFrom(from, to))
            {
                keyBytes += key.Length;
                valueBytes += value.Length;
                count++;
            }

            return (count, keyBytes, valueBytes);
        }

        public void Compact()
        {
            _openedDb.Compact();
        }

    }
}