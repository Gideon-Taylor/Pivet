using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oracle.ManagedDataAccess.Client;
using Pivet.Data.Formatters;
using Pivet.GUI;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pivet.Data
{
    /* This is NOT in the Pivet.Data.Processors namespace because it does not implement IDataProcessor and cannot be used in the DataProviders section of the Config */

    class RawDataProcessor : IDataProcessor
    {
        public event ProgressHandler ProgressChanged;
        public string ItemName => "Raw Data";
        public string ProcessorID => "RawDataProcessor";
        OracleConnection _conn;
        List<string> _prefixes;
        List<RawDataEntry> _entries;
        Dictionary<RawDataEntry,List<RawDataItem>> _selectedItems;
        private string _jobName;
        public int LoadItems(JobConfig job, OracleConnection conn, FilterConfig filters)
        {
            _conn = conn;
            _prefixes = filters.Prefixes;
            _entries = filters.RawData;

            _jobName = job.Name;
            _selectedItems = GetItems();

            return _selectedItems.Sum(k => k.Value.Count);
        }

        private void ReportProgress(double progress)
        {
            if (ProgressChanged != null)
            {
                ProgressChanged(new ProgressEvent() { Progress = progress });
            }
        }
        
        public void ProcessDeletes(string rootFolder)
        {
            foreach (var _item in _entries)
            {
                string outputFolder = rootFolder + Path.DirectorySeparatorChar + _item.Folder;
                if (outputFolder.Contains("{"))
                {
                    /* Likely this raw data is using a variable in its path, ignore that and everything after it */
                    outputFolder = outputFolder.Substring(0, outputFolder.IndexOf("{"));
                }
                if (Directory.Exists(outputFolder))
                {
                    Directory.Delete(outputFolder, true);
                }
            }
        }

        public List<ChangedItem> SaveToDisk(string _outputPath)
        {
            List<ChangedItem> changedItems = new List<ChangedItem>();
            foreach (var _item in _selectedItems)
            {
                string outputFolder = _outputPath + Path.DirectorySeparatorChar + _item.Key.Folder;

                Logger.Write($"Saving Table: {_item.Key.Record}");
                

                foreach (RawDataItem item in _item.Value)
                {
                    var changedItem = SaveRawDataItem(outputFolder, _item.Key.NamePattern, item, _item.Key);

                    changedItems.Add(changedItem);
                }
            }

            return changedItems;
        }


        private ChangedItem SaveRawDataItem(string path, string pattern, RawDataItem item, RawDataEntry rawDataEntry)
        {
            /* build out file name */
            Regex placeHolder = new Regex("{([^}]+)}");
            var filePath = path + Path.DirectorySeparatorChar + pattern;

            var matches = placeHolder.Matches(filePath);
            string invalid = new string(Path.GetInvalidFileNameChars());

            foreach (Match m in matches)
            {
                var col = m.Groups[1].Value;
                var colValue = item.Fields[col].ToString();
                foreach (char c in invalid)
                {
                    colValue = colValue.Replace(c.ToString(), "_");
                }
                filePath = filePath.Replace("{" + col + "}", colValue);
            }
           
	        string oprID;
            if (item.Fields.ContainsKey("LASTUPDOPRID"))
            {
                oprID = item.Fields["LASTUPDOPRID"].ToString();
            } else
            {
                oprID = "RAWDATA";
            }
            

            // Get the formatter for this raw data entry
            var formatter = RawDataFormatterService.GetFormatter(rawDataEntry.Formatter);
            
            // Update file extension based on formatter
            var fileExtension = "." + formatter.FileExtension;
            if (!filePath.EndsWith(fileExtension, StringComparison.OrdinalIgnoreCase))
            {
                // If the pattern doesn't include the extension, or has wrong extension, update it
                var lastDotIndex = filePath.LastIndexOf('.');
                if (lastDotIndex > filePath.LastIndexOf(Path.DirectorySeparatorChar))
                {
                    // Replace existing extension
                    filePath = filePath.Substring(0, lastDotIndex) + fileExtension;
                }
                else
                {
                    // Add extension
                    filePath += fileExtension;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(filePath));
            
            // Format the data using the resolved formatter
            var formattedContent = formatter.FormatData(item, filePath);
            File.WriteAllText(filePath, formattedContent);

            return new ChangedItem(filePath, oprID);
        }


        private (List<string> keyFields, List<string> relatedTables) DiscoverRelatedTables(RawDataEntry item)
        {
            List<string> recordKeyFields = new List<string>();
            List<string> relatedTables = new List<string>();
            
            Logger.Write($"Finding Key Fields for record: {item.Record}");

            bool tableExists = true;
            /* Ensure the table exists */
            using (OracleCommand fieldCount = new OracleCommand("SELECT COUNT(FIELDNAME) FROM PSRECFIELD WHERE RECNAME = :1", _conn))
            {
                fieldCount.Parameters.Add(new OracleParameter() { OracleDbType = OracleDbType.Varchar2, Value = item.Record });
                using (var reader = fieldCount.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.GetInt32(0) == 0)
                        {
                            tableExists = false;
                        }
                    }
                }
            }
            if (tableExists == false)
            {
                Logger.Write($"Skipping record: {item.Record} since it doesn't exist in target database.");
                return (recordKeyFields, relatedTables);
            }
            
            using (OracleCommand keyCommand = new OracleCommand("SELECT FIELDNAME FROM PSRECFIELD WHERE RECNAME = :1 AND MOD(USEEDIT,2) = 1", _conn))
            {
                keyCommand.Parameters.Add(new OracleParameter() { OracleDbType = OracleDbType.Varchar2, Value = item.Record });

                using (var reader = keyCommand.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var keyFieldName = reader.GetString(0);
                        recordKeyFields.Add(keyFieldName);
                    }
                }
            }

            Logger.Write($"Record has {recordKeyFields.Count} keys: {string.Join(", ", recordKeyFields)}");

            Logger.Write("Finding related tables.");

            var keyFieldsForInClause = "'" + string.Join("', '", recordKeyFields) + "'";

            using (OracleCommand relatedTableCommand = new OracleCommand($"SELECT CASE WHEN SQLTABLENAME = ' ' THEN 'PS_' || RECNAME ELSE SQLTABLENAME END FROM PSRECDEFN WHERE RECNAME IN  (SELECT DISTINCT RECNAME FROM PSRECFIELD WHERE FIELDNAME IN({keyFieldsForInClause}) AND MOD(USEEDIT, 2) = 1 GROUP BY RECNAME HAVING COUNT(FIELDNAME) = {recordKeyFields.Count}) AND RECTYPE = 0 AND RECNAME <> '{item.Record}'", _conn))
            {
                using (var reader = relatedTableCommand.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var relatedTable = reader.GetString(0);
                        if (item.RelatedBlacklist.Contains(relatedTable))
                        {
                            continue;
                        }
                        else
                        {
                            relatedTables.Add(relatedTable);
                        }
                    }
                }
            }

            Logger.Write($"Found {relatedTables.Count} Related Tables.");
            return (recordKeyFields, relatedTables);
        }

        private Dictionary<RawDataEntry, List<RawDataItem>> GetItems()
        {
            Dictionary<RawDataEntry, List<RawDataItem>> returnedItems = new Dictionary<RawDataEntry, List<RawDataItem>>();

            foreach(var _item in _entries)
            {
                List<RawDataItem> entryItems = new List<RawDataItem>();
                
                var (recordKeyFields, relatedTables) = DiscoverRelatedTables(_item);
                
                if (recordKeyFields.Count == 0)
                {
                    continue;
                }

                Logger.Write($"Processing top level rows for {_item.Record}");

                string likeString = "";
                if (_item.FilterField.Length > 0)
                {
                    likeString = $"WHERE ({_item.FilterField} LIKE '" + string.Join($"%' OR {_item.FilterField} LIKE '", _prefixes) + "%')";
                }

                /* get the actual table name */
                var topTableName = "";
                using (OracleCommand actualTableName = new OracleCommand($"SELECT CASE WHEN SQLTABLENAME = ' ' THEN 'PS_' || RECNAME ELSE SQLTABLENAME END FROM PSRECDEFN WHERE RECNAME ='{_item.Record}'", _conn))
                {
                    using (var reader = actualTableName.ExecuteReader())
                    {
                        reader.Read();
                        topTableName = reader.GetString(0);
                    }
                }

                if (_item.ExtraCriteria != null)
                {
                    /* Lets allow job name here */
                    var extraCriteria = _item.ExtraCriteria.Replace("{JOB_NAME}", _jobName);

                    if (likeString.Length > 0) {
                        likeString += $" AND {extraCriteria}";
                    } else
                    {
                        likeString = $" WHERE {extraCriteria}";
                    }
                }
                
                using (OracleCommand topLevelRows = new OracleCommand($"SELECT * FROM {topTableName} {likeString} ", _conn))
                {
                    using (var reader = topLevelRows.ExecuteReader())
                    {
                        var dataTable = reader.GetSchemaTable();
                        while (reader.Read())
                        {
                            var rawItem = DataItemFromReader(dataTable, reader);

                            if (_item.IncludeRelated)
                            {
                                LoadRelatedTables(recordKeyFields, relatedTables, rawItem);
                            }
                            entryItems.Add(rawItem);
                        }
                    }
                }

                returnedItems.Add(_item, entryItems);
            }

            return returnedItems;
        }

        public void LoadRelatedTables(List<string> relatedKeys, List<string> relatedTables, RawDataItem topLevelItem)
        {
            /* build the where clause for the selects */
            StringBuilder sb = new StringBuilder();
            sb.Append("WHERE ");
            for (var x = 1; x <= relatedKeys.Count; x++)
            {
                sb.Append(relatedKeys[x - 1]).Append(" = :").Append(x);

                if (x < relatedKeys.Count)
                {
                    sb.Append(" AND ");
                }
            }

            var whereClause = sb.ToString();
            sb.Clear();


            foreach (string relatedTable in relatedTables)
            {
                try
                {
                    using (var secondaryLevel = new OracleCommand($"SELECT * FROM {relatedTable} {whereClause}", _conn))
                    {
                        RawDataRelatedTable relatedTableData = new RawDataRelatedTable();
                        relatedTableData.TableName = relatedTable;
                        /* setup the parameters */
                        foreach (string relatedKey in relatedKeys)
                        {
                            secondaryLevel.Parameters.Add(new OracleParameter() { Value = topLevelItem.Fields[relatedKey] });
                        }

                        using (var reader = secondaryLevel.ExecuteReader())
                        {
                            var dataTable = reader.GetSchemaTable();
                            while (reader.Read())
                            {
                                var relatedRow = RelatedRowFromReader(dataTable, reader);
                                relatedTableData.Rows.Add(relatedRow);
                            }
                        }

                        if (relatedTableData.Rows.Count > 0)
                        {
                            topLevelItem.RelatedTables.Add(relatedTableData);
                        }
                    }
                } catch (Exception ex)
                {
                    /* Table probably hasn't been built yet... */
                }
            }

            topLevelItem.RelatedTables = topLevelItem.RelatedTables.OrderBy(t => t.TableName).ToList();


        }

        public static RawDataItem DataItemFromReader(DataTable dataTable, OracleDataReader reader)
        {
            RawDataItem item = new RawDataItem();

            object[] vals = new object[dataTable.Rows.Count];
            int foo = reader.GetValues(vals);

            for(var x = 0; x < dataTable.Rows.Count; x++)
            {
                var columnName = dataTable.Rows[x].ItemArray[0];
                item.Fields.Add(columnName.ToString(), vals[x]);
            }

            return item;
        }

        public static RawDataRelatedRow RelatedRowFromReader(DataTable dataTable, OracleDataReader reader)
        {
            RawDataRelatedRow row = new RawDataRelatedRow();

            object[] vals = new object[dataTable.Rows.Count];
            int foo = reader.GetValues(vals);

            for(var x = 0; x < dataTable.Rows.Count; x++)
            {
                var columnName = dataTable.Rows[x].ItemArray[0];
                row.Add(columnName.ToString(), vals[x]);
            }

            return row;
        }

        public void TestRelatedTables(string outputPath)
        {
            StringBuilder output = new StringBuilder();
            
            foreach (var _item in _entries)
            {
                var (recordKeyFields, relatedTables) = DiscoverRelatedTables(_item);
                
                if (recordKeyFields.Count == 0)
                {
                    output.AppendLine($"Record: {_item.Record}");
                    output.AppendLine("   [Table does not exist in target database]");
                    output.AppendLine();
                    continue;
                }
                
                output.AppendLine($"Record: {_item.Record}");
                output.AppendLine("Related Records:");
                
                if (relatedTables.Count == 0)
                {
                    output.AppendLine("   [No related tables found]");
                }
                else
                {
                    foreach (var relatedTable in relatedTables.OrderBy(t => t))
                    {
                        output.AppendLine($"   {relatedTable}");
                    }
                }
                output.AppendLine();
            }
            
            File.WriteAllText(Path.Combine(outputPath, "raw-data-test-results.txt"), output.ToString());
            Logger.Write($"Raw data test results written to: {Path.Combine(outputPath, "raw-data-test-results.txt")}");
        }

    }

    public class RawDataItem
    {
        public Dictionary<string, object> Fields = new Dictionary<string, object>();
        public List<RawDataRelatedTable> RelatedTables = new List<RawDataRelatedTable>();

        public bool ShouldSerializeRelatedTables()
        {
            return RelatedTables.Count > 0;
        }

        public override int GetHashCode()
        {
            var encoder = new UTF8Encoding();
            var hash = SHA256.Create();
            var sb = new StringBuilder();

            foreach (var item in Fields.Values)
            {
                sb.Append(item);
            }

            return
                BitConverter.ToInt32(
                    new Rfc2898DeriveBytes(sb.ToString(),
                        hash.ComputeHash(encoder.GetBytes(sb.ToString()))).GetBytes(4),0);
        }

    }

    public class RawDataRelatedRow : Dictionary<string, object>
    {
        // Inherits all Dictionary functionality
        // Serializes directly as {key: value, key: value} without wrapper
    }

    public class RawDataRelatedTable
    {
        public string TableName;
        public List<RawDataRelatedRow> Rows = new List<RawDataRelatedRow>();
    }

}
