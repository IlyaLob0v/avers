-- Oracle 10.2. Only metadata and the snapshot SCN, no subscriber rows.
whenever oserror exit failure
whenever sqlerror exit failure
set termout off echo off feedback off verify off heading off pagesize 0 linesize 2000 trimspool on
spool probe.txt
select 'db=' || name from v$database;
select 'dbid=' || to_char(dbid,'FM99999999999999999999') from v$database;
select 'instance=' || instance_name from v$instance;
select 'version=' || version from v$instance;
select 'charset=' || value from nls_database_parameters where parameter='NLS_CHARACTERSET';
select 'directory=' || directory_path from dba_directories where directory_name=upper('&1');
select 'tables=' || count(*) from dba_tables where owner='JACK' and temporary='N' and nested='NO' and secondary='N' and table_name not like 'BIN$%';
select 'mb=' || ceil(nvl(sum(bytes),0)/1048576) from dba_segments where owner='JACK';
select 'time=' || to_char(systimestamp,'YYYY-MM-DD"T"HH24:MI:SSTZH:TZM') from dual;
select 'scn=' || to_char(current_scn,'FM99999999999999999999') from v$database;
spool off
exit success
